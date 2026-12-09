using System.Text.Json;
using Spectre.Console;
using Spectre.Console.Testing;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Pure unit tests for <see cref="QuestionRequestValidator"/>, <see cref="UserQuestionResult"/>,
/// all four prompt state machines (<see cref="ConfirmPromptModel"/>,
/// <see cref="SingleSelectPromptModel"/>, <see cref="MultiSelectPromptModel"/>,
/// <see cref="TextPromptModel"/>), and <see cref="QuestionPromptView"/>.
/// </summary>
public class QuestionModelsAndModelTests
{
    // ── validation ──────────────────────────────────────────────────────────

    [Fact]
    public void TryValidate_RejectsUnknownTypeAndBlankQuestion()
    {
        var (req1, err1) = QuestionRequestValidator.TryValidate("slider", "Pick a value");
        Assert.Null(req1);
        Assert.Contains("confirm", err1);

        var (req2, err2) = QuestionRequestValidator.TryValidate("confirm", "   \n\t  ");
        Assert.Null(req2);
        Assert.Contains("question", err2);
    }

    [Fact]
    public void TryValidate_SingleSelect_EnforcesOptionBoundsAndDuplicateIds()
    {
        var (tooFew, errFew) = QuestionRequestValidator.TryValidate(
            "single_select", "Pick one", options: [new("Only one")]);
        Assert.Null(tooFew);
        Assert.Contains("between 2 and 20", errFew);

        var tooManyOpts = Enumerable.Range(1, 21).Select(i => new QuestionOptionInput($"Opt {i}")).ToList();
        var (tooMany, errMany) = QuestionRequestValidator.TryValidate(
            "single_select", "Pick one", options: tooManyOpts);
        Assert.Null(tooMany);
        Assert.Contains("between 2 and 20", errMany);

        var (dupExplicit, errDup) = QuestionRequestValidator.TryValidate(
            "single_select", "Pick one",
            options: [new("First", Id: "same"), new("Second", Id: "SAME")]);
        Assert.Null(dupExplicit);
        Assert.Contains("duplicate option id", errDup);

        var (reserved, errReserved) = QuestionRequestValidator.TryValidate(
            "single_select", "Pick one",
            options: [new("A", Id: UserQuestionResult.OtherOptionId), new("B")]);
        Assert.Null(reserved);
        Assert.Contains("reserved", errReserved);

        // Blank IDs default to label and auto-disambiguate if labels collide.
        var (valid, errValid) = QuestionRequestValidator.TryValidate(
            "single_select", "Pick one",
            options: [new("Same"), new("Same")]);
        Assert.Null(errValid);
        Assert.NotNull(valid);
        Assert.Equal("Same", valid.Options[0].Id);
        Assert.Equal("Same_2", valid.Options[1].Id);
    }

    [Fact]
    public void TryValidate_MultiSelect_ValidatesMinMaxBounds()
    {
        var opts = new List<QuestionOptionInput> { new("A"), new("B") };

        var (_, negMin) = QuestionRequestValidator.TryValidate(
            "multi_select", "Pick", options: opts, minSelections: -1);
        Assert.Contains("cannot be negative", negMin);

        var (_, minTooHigh) = QuestionRequestValidator.TryValidate(
            "multi_select", "Pick", options: opts, allowOther: false, minSelections: 3);
        Assert.Contains("exceeds available choices", minTooHigh);

        var (_, maxLessThanMin) = QuestionRequestValidator.TryValidate(
            "multi_select", "Pick", options: opts, minSelections: 2, maxSelections: 1);
        Assert.Contains("cannot be less than", maxLessThanMin);

        // allowOther counts toward available choices.
        var (withOther, errWithOther) = QuestionRequestValidator.TryValidate(
            "multi_select", "Pick", options: opts, allowOther: true, minSelections: 3, maxSelections: 10);
        Assert.Null(errWithOther);
        Assert.NotNull(withOther);
        Assert.Equal(3, withOther.MinSelections);
        Assert.Equal(3, withOther.MaxSelections); // clamped to totalChoices
    }

    [Fact]
    public void TryValidate_StripsAnsiAndControlCharactersAndCapsLengths()
    {
        var dirtyTitle = "\u001b[31mEvil\u001b[0m\x07\nTitle " + new string('X', 200);
        var dirtyQuestion = "\u001b]0;WindowTitle\u0007Line 1\r\nLine 2\x01";

        var (req, err) = QuestionRequestValidator.TryValidate(
            "confirm", dirtyQuestion, title: dirtyTitle, defaultValue: "NO");

        Assert.Null(err);
        Assert.NotNull(req);
        Assert.DoesNotContain("\u001b", req.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("\x07", req.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", req.Title, StringComparison.Ordinal);
        Assert.True(req.Title!.Length <= QuestionRequestValidator.MaxTitleChars);
        Assert.DoesNotContain("\u001b", req.Question, StringComparison.Ordinal);
        Assert.DoesNotContain("\x01", req.Question, StringComparison.Ordinal);
        Assert.Contains("Line 1\nLine 2", req.Question);
        Assert.Equal("no", req.DefaultValue);
    }

    // ── JSON serialization & compact summary ────────────────────────────────

    [Fact]
    public void Result_ToJson_ProducesExpectedDeterministicShapes()
    {
        var confirmJson = JsonDocument.Parse(UserQuestionResult.Confirm(true).ToJson()).RootElement;
        Assert.Equal("answered", confirmJson.GetProperty("status").GetString());
        Assert.Equal("confirm", confirmJson.GetProperty("type").GetString());
        Assert.True(confirmJson.GetProperty("value").GetBoolean());
        Assert.Equal("Yes", confirmJson.GetProperty("label").GetString());

        var otherJson = JsonDocument.Parse(UserQuestionResult.SingleOther("Postgres", truncated: true).ToJson()).RootElement;
        Assert.Equal("single_select", otherJson.GetProperty("type").GetString());
        Assert.Equal(UserQuestionResult.OtherOptionId, otherJson.GetProperty("value").GetString());
        Assert.True(otherJson.GetProperty("is_other").GetBoolean());
        Assert.Equal("Postgres", otherJson.GetProperty("custom_text").GetString());
        Assert.True(otherJson.GetProperty("truncated").GetBoolean());

        var multiJson = JsonDocument.Parse(UserQuestionResult.Multi(
            [new("a", "Alpha", null, false, false)], customText: null).ToJson()).RootElement;
        Assert.Equal("multi_select", multiJson.GetProperty("type").GetString());
        Assert.Equal("a", multiJson.GetProperty("values")[0].GetString());
        Assert.Equal(JsonValueKind.Null, multiJson.GetProperty("custom_text").ValueKind);

        var cancelJson = JsonDocument.Parse(UserQuestionResult.Cancelled(UserQuestionKind.Text).ToJson()).RootElement;
        Assert.Equal("cancelled", cancelJson.GetProperty("status").GetString());
        Assert.Equal("text", cancelJson.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(cancelJson.GetProperty("reason").GetString()));
    }

    [Fact]
    public void Result_ToCompactSummary_FormatsEachKindCleanly()
    {
        Assert.Equal("Yes", UserQuestionResult.Confirm(true).ToCompactSummary());
        Assert.Equal("No", UserQuestionResult.Confirm(false).ToCompactSummary());
        Assert.Equal("cancelled", UserQuestionResult.Cancelled(UserQuestionKind.Confirm).ToCompactSummary());
        Assert.Equal("SQLite", UserQuestionResult.SingleOption(new("sqlite", "SQLite", null, false, false)).ToCompactSummary());
        Assert.Equal("Other: Postgres", UserQuestionResult.SingleOther("Postgres").ToCompactSummary());
        Assert.Equal("none selected", UserQuestionResult.Multi([]).ToCompactSummary());
        Assert.Equal("2 selected", UserQuestionResult.Multi([
            new("a", "A", null, false, false),
            new("b", "B", null, false, false),
        ]).ToCompactSummary());
        Assert.Equal("\"hello world\"", UserQuestionResult.Text("hello\nworld").ToCompactSummary());
        Assert.Equal("(empty)", UserQuestionResult.Text("").ToCompactSummary());
    }

    // ── state machines ──────────────────────────────────────────────────────

    [Fact]
    public void ConfirmPromptModel_DefaultFocusAndCyclingWork()
    {
        var (reqDefault, _) = QuestionRequestValidator.TryValidate("confirm", "Proceed?");
        var model = new ConfirmPromptModel(reqDefault!);
        Assert.Equal(ConfirmButton.Yes, model.FocusedButton);
        Assert.Equal(3, model.Buttons.Count);

        model.Move(-1); // clamps at 0
        Assert.Equal(ConfirmButton.Yes, model.FocusedButton);
        model.Cycle(-1); // wraps to Cancel
        Assert.Equal(ConfirmButton.Cancel, model.FocusedButton);
        model.Cycle(1); // wraps back to Yes
        Assert.Equal(ConfirmButton.Yes, model.FocusedButton);

        var (reqNo, _) = QuestionRequestValidator.TryValidate("confirm", "Proceed?", defaultValue: "no", allowCancel: false);
        var modelNo = new ConfirmPromptModel(reqNo!);
        Assert.Equal(ConfirmButton.No, modelNo.FocusedButton);
        Assert.Equal(2, modelNo.Buttons.Count);
    }

    [Fact]
    public void SingleSelectPromptModel_ResolvesDefaultOrRecommended_AndHandlesOther()
    {
        var (req, _) = QuestionRequestValidator.TryValidate(
            "single_select", "Backend?",
            options:
            [
                new("SQLite", Id: "sqlite"),
                new("Redis", Id: "redis", Recommended: true),
                new("Memory", Id: "mem"),
            ],
            allowOther: true);

        var model = new SingleSelectPromptModel(req!);
        Assert.Equal(1, model.Cursor); // Redis is recommended
        Assert.Equal(4, model.RowCount);

        model.MoveToEnd();
        Assert.True(model.IsOnOtherRow);
        model.EnterOtherMode();
        Assert.True(model.IsOtherMode);

        // Empty custom answer rejected with helpful notice.
        Assert.False(model.TryCommitOther(out var emptyRes));
        Assert.Null(emptyRes);
        Assert.NotNull(model.Notice);

        model.OtherBuffer.InsertText("PostgreSQL");
        Assert.True(model.TryCommitOther(out var res));
        Assert.NotNull(res);
        Assert.True(res.IsOther);
        Assert.Equal("PostgreSQL", res.CustomText);

        // Explicit defaultValue wins over Recommended.
        var (reqDef, _) = QuestionRequestValidator.TryValidate(
            "single_select", "Backend?",
            options:
            [
                new("SQLite", Id: "sqlite"),
                new("Redis", Id: "redis", Recommended: true),
                new("Memory", Id: "mem"),
            ],
            defaultValue: "mem");
        var modelDef = new SingleSelectPromptModel(reqDef!);
        Assert.Equal(2, modelDef.Cursor);
    }

    [Fact]
    public void MultiSelectPromptModel_EnforcesMinMax_ToggleAll_AndOther()
    {
        var (req, _) = QuestionRequestValidator.TryValidate(
            "multi_select", "Pick tests",
            options:
            [
                new("Unit", Id: "unit", Selected: true),
                new("Integration", Id: "int"),
                new("E2E", Id: "e2e"),
            ],
            allowOther: true,
            minSelections: 1,
            maxSelections: 2);

        var model = new MultiSelectPromptModel(req!);
        Assert.Equal(1, model.SelectedCount);
        Assert.True(model.IsChecked(0));

        // Unchecking leaves 0 -> submit fails with min notice.
        model.ToggleCurrent();
        Assert.Equal(0, model.SelectedCount);
        Assert.False(model.TrySubmit(out _));
        Assert.Contains("at least 1", model.Notice);

        // ToggleAll respects maxSelections = 2.
        model.ToggleAll();
        Assert.Equal(2, model.SelectedCount);
        Assert.Contains("maximum of 2", model.Notice);

        // Trying to toggle 3rd option is blocked.
        model.Move(2);
        model.ToggleCurrent();
        Assert.Equal(2, model.SelectedCount);
        Assert.Contains("At most 2", model.Notice);

        // Uncheck index 1, then toggle Other… and enter custom text.
        model.Move(-1);
        model.ToggleCurrent(); // now only index 0 checked
        Assert.Equal(1, model.SelectedCount);
        model.MoveToEnd();
        model.ToggleCurrent();
        Assert.True(model.IsOtherMode);
        model.OtherBuffer.InsertText("Mutation tests");
        Assert.True(model.TryCommitOther());
        Assert.False(model.IsOtherMode);
        Assert.True(model.OtherChecked);
        Assert.Equal(2, model.SelectedCount);

        Assert.True(model.TrySubmit(out var result));
        Assert.NotNull(result);
        Assert.Equal(["unit", UserQuestionResult.OtherOptionId], result.SelectedValues);
        Assert.Equal("Mutation tests", result.CustomText);
    }

    [Fact]
    public void TextPromptModel_RespectsDefault_AllowEmpty_AndMaxCap()
    {
        var (req, _) = QuestionRequestValidator.TryValidate(
            "text", "Namespace?", defaultValue: "SharpCoder.Cli", allowEmpty: false);
        var model = new TextPromptModel(req!);
        Assert.Equal("SharpCoder.Cli", model.Buffer.Expand());

        model.Buffer.Clear();
        Assert.False(model.TrySubmit(out _));
        Assert.Contains("cannot be empty", model.Notice);

        var huge = new string('a', QuestionRequestValidator.MaxAnswerChars + 50);
        model.Buffer.InsertText(huge);
        Assert.True(model.TrySubmit(out var result));
        Assert.NotNull(result);
        Assert.True(result.WasTruncated);
        Assert.Equal(QuestionRequestValidator.MaxAnswerChars, result.TextValue!.Length);
    }

    // ── view rendering ──────────────────────────────────────────────────────

    [Fact]
    public void View_BuildQuestionPanel_RendersMarkdownAndEscapesTitleMarkup()
    {
        var (req, _) = QuestionRequestValidator.TryValidate(
            "single_select",
            "## Choose target\n\nPick **one** of:\n\n- `SQLite`\n- `Redis`\n\n```csharp\nvar x = 1;\n```",
            title: "[red]Storage[/] backend",
            options: [new("SQLite"), new("Redis")]);

        var console = new TestConsole();
        console.Profile.Width = 80;
        SpectreWidgets.WriteWidget(console, QuestionPromptView.BuildQuestionPanel(req!));

        var output = console.Output;
        Assert.Contains("Question", output);
        Assert.Contains("[red]Storage[/] backend", output); // escaped literal, not parsed as Spectre markup
        Assert.Contains("single-select", output);
        Assert.Contains("Choose target", output);
        Assert.Contains("SQLite", output);
        Assert.Contains("var x = 1;", output);
        Assert.Contains("╔", output); // BoxBorder.Double
    }

    [Theory]
    [InlineData(ColorSystem.NoColors)]
    [InlineData(ColorSystem.Standard)]
    [InlineData(ColorSystem.EightBit)]
    [InlineData(ColorSystem.TrueColor)]
    public void View_FitsAllLinesWithinWidth_AcrossColorSystemsAndWideChars(ColorSystem colors)
    {
        var (req, _) = QuestionRequestValidator.TryValidate(
            "multi_select",
            "Pick options",
            options:
            [
                new("日本語の長い選択肢テスト — wide characters 🚀🔥", Description: "説明テキスト with \u001b[31mANSI\u001b[0m"),
                new("Second option with a very long label that exceeds forty columns easily", Recommended: true),
            ],
            allowOther: true);

        const int width = 42;
        var model = new MultiSelectPromptModel(req!);
        var detailRows = QuestionPromptView.ComputeMultiSelectDetailRows(model, width);
        var lines = QuestionPromptView.RenderMultiSelect(model, width, windowRows: 3, colorSystem: colors, detailRows: detailRows);

        Assert.Equal(QuestionPromptView.MultiSelectRegionRows(3, detailRows), lines.Count);
        foreach (var line in lines)
        {
            var plain = StripAnsi(line);
            Assert.True(ToolDisplayFormatters.CellWidth(plain) <= width - 1,
                $"Line exceeded width-1 ({width - 1}): '{plain}' (cells={ToolDisplayFormatters.CellWidth(plain)})");
            Assert.DoesNotContain("\u001b[31m", line, StringComparison.Ordinal); // injected red ANSI stripped
        }
    }

    [Fact]
    public void View_WrapCells_WrapsWordsSplitsOversizedTokensAndClipsOnlyOnMaxLines()
    {
        // Normal word wrapping with smaller first-line budget.
        var wrapped = QuestionPromptView.WrapCells(
            "Alpha beta gamma delta epsilon",
            firstLineMaxCells: 12,
            continuationMaxCells: 18);
        Assert.Equal(["Alpha beta", "gamma delta", "epsilon"], wrapped);

        // Max lines reached with overflow adds ellipsis on the final line only.
        var capped = QuestionPromptView.WrapCells(
            "Alpha beta gamma delta epsilon",
            firstLineMaxCells: 12,
            continuationMaxCells: 12,
            maxLines: 2);
        Assert.Equal(2, capped.Count);
        Assert.Equal("Alpha beta", capped[0]);
        Assert.EndsWith("…", capped[1]);
        Assert.True(ToolDisplayFormatters.CellWidth(capped[1]) <= 12);

        // Exact fit within maxLines does NOT add an ellipsis.
        var exact = QuestionPromptView.WrapCells("Alpha beta gamma", 10, 10, maxLines: 2);
        Assert.Equal(["Alpha beta", "gamma"], exact);

        // Wide CJK + emoji token longer than line width splits cleanly on grapheme boundaries.
        var wide = QuestionPromptView.WrapCells("日本語テスト🚀🔥", 6, 6);
        Assert.Equal(["日本語", "テスト", "🚀🔥"], wide);
        foreach (var line in wide)
            Assert.True(ToolDisplayFormatters.CellWidth(line) <= 6);
    }

    [Fact]
    public void View_SingleSelect_WrapsLongDescriptionAcrossMultipleLinesWithFixedHeight()
    {
        const string longDesc =
            "Stores all state inside a single embedded SQLite database file on disk with zero external " +
            "services to manage, transactional crash safety, and automatic migrations across upgrades.";
        var (req, err) = QuestionRequestValidator.TryValidate(
            "single_select",
            "Choose backend",
            options:
            [
                new("SQLite", Id: "sqlite", Description: longDesc),
                new("Memory", Id: "mem"),
            ],
            allowOther: true);
        Assert.Null(err);

        const int width = 60;
        var model = new SingleSelectPromptModel(req!);
        var detailRows = QuestionPromptView.ComputeSingleSelectDetailRows(model, width, windowRows: 3);
        Assert.True(detailRows >= 3, $"Expected >= 3 wrapped detail lines at width {width}, got {detailRows}");

        // Option 0: full description visible across wrapped detail lines (no truncation ellipsis).
        var lines0 = QuestionPromptView.RenderSingleSelect(model, width, windowRows: 3, ColorSystem.TrueColor, detailRows);
        Assert.Equal(QuestionPromptView.SingleSelectRegionRows(3, detailRows), lines0.Count);
        var joinedDetail0 = string.Join(' ', lines0.Skip(3).Take(detailRows).Select(l => StripAnsi(l).Replace("│", string.Empty).Trim()));
        Assert.Equal(longDesc, joinedDetail0);

        // Option 1 (no description): exact same total line count so repaint never drifts.
        model.Move(1);
        var lines1 = QuestionPromptView.RenderSingleSelect(model, width, windowRows: 3, ColorSystem.TrueColor, detailRows);
        Assert.Equal(lines0.Count, lines1.Count);

        // Other… sub-mode: also preserves exact same total line count.
        model.Move(1);
        model.EnterOtherMode();
        var linesOther = QuestionPromptView.RenderSingleSelect(model, width, windowRows: 3, ColorSystem.TrueColor, detailRows);
        Assert.Equal(lines0.Count, linesOther.Count);
    }

    [Fact]
    public void View_MultiSelect_WrapsLongDescriptionAndKeepsDedicatedStatusRow()
    {
        const string longDesc =
            "Runs the full end-to-end integration test suite against realistic provider wire fixtures " +
            "and local sandboxed processes, catching serialization and tool-loop regressions.";
        var (req, err) = QuestionRequestValidator.TryValidate(
            "multi_select",
            "Choose suites",
            options:
            [
                new("Integration", Id: "int", Description: longDesc),
                new("Unit", Id: "unit"),
            ],
            allowOther: false,
            minSelections: 1);
        Assert.Null(err);

        const int width = 60;
        var model = new MultiSelectPromptModel(req!);
        var detailRows = QuestionPromptView.ComputeMultiSelectDetailRows(model, width);
        Assert.True(detailRows >= 3);

        // Trigger validation notice: notice appears on status row while description remains intact.
        Assert.False(model.TrySubmit(out _));
        var lines = QuestionPromptView.RenderMultiSelect(model, width, windowRows: 2, ColorSystem.TrueColor, detailRows);
        Assert.Equal(QuestionPromptView.MultiSelectRegionRows(2, detailRows), lines.Count);

        var joinedDetail = string.Join(' ', lines.Skip(2).Take(detailRows).Select(l => StripAnsi(l).Replace("│", string.Empty).Trim()));
        Assert.Equal(longDesc, joinedDetail);
        Assert.Contains("Select at least 1 option", StripAnsi(lines[2 + detailRows]));

        // Without any descriptions and without Other…, zero detail rows are reserved.
        var (plainReq, _) = QuestionRequestValidator.TryValidate(
            "multi_select", "Pick", options: [new("A"), new("B")], allowOther: false);
        var plainModel = new MultiSelectPromptModel(plainReq!);
        Assert.Equal(0, QuestionPromptView.ComputeMultiSelectDetailRows(plainModel, width));
        var plainLines = QuestionPromptView.RenderMultiSelect(plainModel, width, windowRows: 2);
        Assert.Equal(4, plainLines.Count); // 2 options + 1 status + 1 hint
    }

    [Fact]
    public void ComputeSelectLayout_StaysWithinViewportBudgetOnTightTerminals()
    {
        // Tightest rich terminal: 40x10 with 8 options and a 7-line description.
        var (windowTight, detailTight) = TerminalQuestionPrompter.ComputeSelectLayout(
            rowCount: 8,
            height: 10,
            fixedChromeRows: QuestionPromptView.SingleSelectFixedChromeRows,
            minDetailRows: 1,
            _ => 7);
        var totalTight = QuestionPromptView.SingleSelectRegionRows(windowTight, detailTight);
        Assert.True(totalTight < 10, $"Expected region ({totalTight}) < terminal height (10)");
        Assert.True(windowTight >= 2);
        Assert.True(detailTight >= 2);

        // Standard 80x24 terminal with 4 options and a 4-line description fits both without shrinking.
        var (windowStd, detailStd) = TerminalQuestionPrompter.ComputeSelectLayout(
            rowCount: 4,
            height: 24,
            fixedChromeRows: QuestionPromptView.MultiSelectFixedChromeRows,
            minDetailRows: 0,
            _ => 4);
        Assert.Equal(4, windowStd);
        Assert.Equal(4, detailStd);
    }

    private static string StripAnsi(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, "\u001b\\[[0-9;?]*[ -/]*[@-~]", string.Empty);
}
