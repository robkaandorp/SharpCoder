using System.Text;
using System.Text.Json;
using SharpCoder.Providers.Web;

namespace SharpCoder.Providers.Tests.Web;

/// <summary>Direct logical-line and UTF-8 renderer contracts, independent of HTTP and transforms.</summary>
public sealed class WebToolRendererTests
{
    private static readonly WebToolRenderer.SearchRow Row = new("T", "U", "C");

    [Fact]
    public void Fetch_OversizedLink_BlocksLaterLink_AndReportsTruncation()
    {
        Assert.Equal("Title: T\nContent: C\nLinks:\n\nTRUNCATED",
            Fetch("T", "C", [new string('L', 100), "L"], displayBytes: 64, maxLines: 10));
        Assert.Equal("Title: T\nContent: C\nLinks:\nfirst\n\nTRUNCATED",
            Fetch("T", "C", ["first\n" + new string('X', 100), "later"], displayBytes: 64, maxLines: 10));
    }

    [Theory]
    [InlineData(42, "Title: T\n\nRESULTS-OMITTED\n\nTRUNCATED")]
    [InlineData(41, "Title: T\n\nRESULTS-OMITTED\n\nTRUNCATED")]
    [InlineData(43, "Title: T\nURL: U\nContent: C\n\nRESULTS-OMITTED")]
    public void Search_OmissionBoundaries_UseExactSeparatorAndNoticeCost(int cap, string expected)
    {
        Assert.Equal(expected, WebToolRenderer.Search([Row], resultsOmitted: true, cap));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(19)]
    public void Message_ExactCapWithoutOverflow_DoesNotInventTruncationNotice(int cap)
    {
        var output = WebToolRenderer.Message("1234567890", cap);
        Assert.Equal("1234567890", output);
        Assert.Equal(10, Encoding.UTF8.GetByteCount(output));
    }

    [Fact]
    public void Message_ExactCapWithOverflow_RetainsContentAndRequiredNotice()
    {
        const string source = "1234567\nX\n\nTRUNCATED";
        Assert.Equal(20, Encoding.UTF8.GetByteCount(source));
        Assert.Equal(source, WebToolRenderer.Message(source, 20));
        Assert.Equal("1234567\n\nTRUNCATED", WebToolRenderer.Message(source, 19));
    }

    [Fact]
    public void Fetch_Golden_TitleContentAndOneLink_IsExact()
    {
        Assert.Equal("Title: T\nContent: C\nLinks:\nL", Fetch("T", "C", ["L"]));
    }

    [Fact]
    public void Fetch_FinalEmptyContentLine_IsSignificantWithAndWithoutLinks()
    {
        Assert.Equal("Title: T\nContent: C\n\nLinks:\nL", Fetch("T", "C\n", ["L"]));
        Assert.Equal("Title: T\nContent: C\n", Fetch("T", "C\n", []));
    }

    [Fact]
    public void Search_Golden_BlocksHaveOneEmptySeparatorLine()
    {
        var output = WebToolRenderer.Search([Row, new WebToolRenderer.SearchRow("T2", "U2", "C2")], false, 65536);
        Assert.Equal("Title: T\nURL: U\nContent: C\n\nTitle: T2\nURL: U2\nContent: C2", output);
    }

    [Fact]
    public void Search_OmissionOnlyGolden_IsExact()
    {
        Assert.Equal("Title: T\nURL: U\nContent: C\n\nRESULTS-OMITTED",
            WebToolRenderer.Search([Row], true, 65536));
    }

    [Fact]
    public void Search_OmissionAndByteTruncation_WithNoSelectedLines_IsExactCombinedNotice()
    {
        var output = WebToolRenderer.Search([Row], true, 26);
        Assert.Equal("RESULTS-OMITTED\n\nTRUNCATED", output);
        Assert.Equal(26, Encoding.UTF8.GetByteCount(output));
        Assert.Equal(26, Encoding.UTF8.GetByteCount("RESULTS-OMITTED\n\nTRUNCATED"));
    }

    [Theory]
    [InlineData("C", new[] { "C" })]
    [InlineData("C\n", new[] { "C", "" })]
    [InlineData("", new[] { "" })]
    public void Message_EmptyAndFinalEmptyLines_UseExactJoinSemantics(string value, string[] expectedLines)
    {
        var output = WebToolRenderer.Message(value, 65536);
        Assert.Equal(string.Join("\n", expectedLines), output);
        Assert.Equal(Math.Max(0, expectedLines.Length - 1), output.Count(c => c == '\n'));
    }

    [Fact]
    public void Fields_MultilineCrlfAndLoneCr_PrefixOnlyFirstLineAndPreserveContinuation()
    {
        var output = WebToolRenderer.Fetch("T\r\nT2\rT3", "C\rC2", ["L1\r\nL2"], 65536, 100);
        Assert.Equal("Title: T\nT2\nT3\nContent: C\nC2\nLinks:\nL1\nL2", output);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Fetch_MultilineTruncation_OneOrTwoLineBudget_IsNoticeAlone(int maxLines)
    {
        Assert.Equal("TRUNCATED", Fetch("T", "C", ["L"], maxLines: maxLines));
    }

    [Fact]
    public void Fetch_ThreeLineBudget_RetainsOneContentLineBlankAndTruncated()
    {
        Assert.Equal("Title: T\n\nTRUNCATED", Fetch("T", "C", ["L"], maxLines: 3));
    }

    [Fact]
    public void Fetch_ByteTruncationWithNoRetainedContent_HasNoLeadingBlank()
    {
        var output = Fetch("éééé", "C", [], displayBytes: 16);
        Assert.Equal("TRUNCATED", output);
    }

    [Fact]
    public void Fetch_FinalEmptyLineOmittedByCap_EmitsTruncated()
    {
        const string full = "Title: T\nContent: C\n";
        var output = Fetch("T", "C\n", [], displayBytes: Encoding.UTF8.GetByteCount(full) - 1);
        Assert.Equal("Title: T\n\nTRUNCATED", output);
    }

    [Fact]
    public void Utf8Cap_NeverSplitsMultibyteSequenceOrPartialLogicalLine()
    {
        var full = Fetch("é", new string('C', 100), [], displayBytes: 1000);
        var byteCount = Encoding.UTF8.GetByteCount(full);
        var iterations = 0;
        for (var cap = OllamaWebTools.MinimumDisplayBytes; cap <= byteCount + 2; cap++)
        {
            iterations++;
            var output = Fetch("é", new string('C', 100), [], displayBytes: cap);
            Assert.True(Encoding.UTF8.GetByteCount(output) <= cap);
            Assert.Equal(Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(output)), output);
            Assert.DoesNotContain("Title: ", output.Replace("Title: é", string.Empty), StringComparison.Ordinal);
            if (output == "TRUNCATED") continue; // notice-alone has no retained suffix to slice
            if (output.EndsWith("\n\nTRUNCATED", StringComparison.Ordinal))
            {
                var prefix = output[..^"\n\nTRUNCATED".Length];
                Assert.StartsWith(prefix + "\n", full, StringComparison.Ordinal);
            }
            else Assert.Equal(full, output);
        }
        Assert.True(iterations > 50, $"Expected a substantive cap sweep, got {iterations} iterations.");
        Assert.Equal("Title: é\n\nTRUNCATED", Fetch("é", new string('C', 100), [], displayBytes: Encoding.UTF8.GetByteCount("Title: é\n\nTRUNCATED")));
    }

    [Fact]
    public void ExactFitWithoutTruncation_DoesNotReserveAnUnusedNotice()
    {
        var output = Fetch("é", "C", [], displayBytes: Encoding.UTF8.GetByteCount("Title: é\nContent: C"));
        Assert.Equal("Title: é\nContent: C", output);
    }

    [Fact]
    public void LiteralTable_ContainsEveryFixedLiteralAndComputesMinimumSolelyFromIt()
    {
        Assert.Contains("Unexpected tool failure.", WebToolDisplayLiterals.All);
        Assert.Contains("Tool output transformation failed.", WebToolDisplayLiterals.All);
        Assert.Contains("RESULTS-OMITTED\n\nTRUNCATED", WebToolDisplayLiterals.All);
        Assert.Equal(26, Encoding.UTF8.GetByteCount("RESULTS-OMITTED\n\nTRUNCATED"));
        Assert.Equal(WebToolDisplayLiterals.All.Max(Encoding.UTF8.GetByteCount), OllamaWebTools.MinimumDisplayBytes);
        Assert.True(OllamaWebTools.MinimumDisplayBytes >= 26);
    }

    [Fact]
    public void Search_BothNotices_RetainsOmissionFirstAndTruncatedLastWithContent()
    {
        const string title = "Title: T";
        var cap = Encoding.UTF8.GetByteCount(title + "\n\nRESULTS-OMITTED\n\nTRUNCATED");
        Assert.Equal(title + "\n\nRESULTS-OMITTED\n\nTRUNCATED", WebToolRenderer.Search([Row], true, cap));
    }

    [Fact]
    public void Fetch_MultibyteOneByteShort_DropsWholeLineWithoutSplittingUtf8()
    {
        const string full = "Title: é\nContent: CC";
        var cap = Encoding.UTF8.GetByteCount(full);
        Assert.Equal(full, Fetch("é", "CC", [], displayBytes: cap));
        Assert.Equal("Title: é\n\nTRUNCATED", Fetch("é", "CC", [], displayBytes: cap - 1));
    }

    [Fact]
    public void Fetch_ByteCap_JoiningLfAlsoRequiresCapacity()
    {
        const string full = "Title: T\nContent: CC";
        var cap = Encoding.UTF8.GetByteCount(full);
        Assert.Equal(full, Fetch("T", "CC", [], displayBytes: cap));
        Assert.Equal("Title: T\n\nTRUNCATED", Fetch("T", "CC", [], displayBytes: cap - 1));
    }

    [Fact]
    public void Fetch_TruncationBoundaries_RetainLongestWholeLinePrefixAtExactFitAndOneByteShort()
    {
        const string title = "Title: T";
        const string retained = title + "\n\nTRUNCATED";
        var cap = Encoding.UTF8.GetByteCount(retained);
        Assert.Equal(retained, Fetch("T", "CC", [], displayBytes: cap));
        Assert.Equal(retained, Fetch("T", "CCC", [], displayBytes: cap));
        Assert.Equal("TRUNCATED", Fetch("T", "CC", [], displayBytes: cap - 1));
        Assert.Equal("TRUNCATED", Fetch("éééé", "CC", [], displayBytes: 16));
    }

    [Fact]
    public void Fetch_IterativeBacktracking_RemovesOnlyLinesNeededForTheFinalSuffix()
    {
        const string retained = "Title: T\nContent: C\n\nTRUNCATED";
        var cap = Encoding.UTF8.GetByteCount(retained);
        Assert.Equal(retained, Fetch("T", "C", [new string('L', 20)], displayBytes: cap));
        Assert.Equal("Title: T\n\nTRUNCATED", Fetch("T", "C", [new string('L', 20)], displayBytes: cap - 1));
        Assert.Equal("Title: T\nContent: C\n\n\nTRUNCATED",
            Fetch("T", "C\n", [new string('L', 20)], displayBytes: 34, maxLines: 5));
    }

    [Fact]
    public void Fetch_IterativeBacktracking_RetainsTwoContentLinesBeforeSuffixFitting()
    {
        const string expected = "Title: T\nContent: C1\nC2\n\nTRUNCATED";
        var cap = Encoding.UTF8.GetByteCount(expected);
        Assert.Equal(expected, Fetch("T", "C1\nC2\nC3", [new string('L', 30)], displayBytes: cap));
        Assert.Equal("Title: T\nContent: C1\n\nTRUNCATED",
            Fetch("T", "C1\nC2\nC3", [new string('L', 30)], displayBytes: cap - 1));
        Assert.True(Encoding.UTF8.GetByteCount(expected) <= cap);
    }

    [Fact]
    public void Fetch_MultibyteBoundaries_AtSeveralPositions_NeverSplitUtf8OrRetainPartialLines()
    {
        var iterations = 0;
        foreach (var content in new[] { "é\nC2\nC3\nC4\nC5\nC6", "C1\né\nC3\nC4\nC5\nC6", "C1\nC2\n😀\nC4\nC5\nC6" })
        {
            var full = Fetch("T", content, [], displayBytes: 1000);
            var firstReachable = Math.Max(
                OllamaWebTools.MinimumDisplayBytes,
                Encoding.UTF8.GetByteCount("TRUNCATED"));
            for (var cap = firstReachable; cap < Encoding.UTF8.GetByteCount(full); cap++)
            {
                var output = Fetch("T", content, [], displayBytes: cap);
                Assert.True(Encoding.UTF8.GetByteCount(output) <= cap);
                Assert.True(output == "TRUNCATED" || output.EndsWith("\n\nTRUNCATED", StringComparison.Ordinal));
                if (output != "TRUNCATED")
                {
                    var prefix = output[..^"\n\nTRUNCATED".Length];
                    Assert.StartsWith(prefix + "\n", full, StringComparison.Ordinal);
                }
                iterations++;
            }
        }
        Assert.True(iterations > 0, "The multibyte budget sweep must execute real cases.");
    }

    [Fact]
    public void Search_TruncationBoundaries_KeepOmissionBeforeTruncatedAtEveryNeighbor()
    {
        const string retained = "Title: T\n\nRESULTS-OMITTED\n\nTRUNCATED";
        var cap = Encoding.UTF8.GetByteCount(retained);
        Assert.Equal(retained, WebToolRenderer.Search([Row], true, cap));
        Assert.Equal("RESULTS-OMITTED\n\nTRUNCATED", WebToolRenderer.Search([Row], true, cap - 1));
        Assert.Equal("RESULTS-OMITTED\n\nTRUNCATED", WebToolRenderer.Search([Row], true, 26));
    }

    [Fact]
    public void Fetch_JoiningLfAndFinalEmptyLineBoundaries_AreCountedExactly()
    {
        const string withEmpty = "Title: T\nContent: CC\n";
        Assert.Equal(withEmpty, Fetch("T", "CC\n", [], displayBytes: Encoding.UTF8.GetByteCount(withEmpty)));
        Assert.Equal("Title: T\n\nTRUNCATED",
            Fetch("T", "CC\n", [], displayBytes: Encoding.UTF8.GetByteCount("Title: T\n\nTRUNCATED")));
    }

    [Fact]
    public void Fetch_RetainedEmptyLineAndNoticeSeparator_AreDistinctLogicalLines()
    {
        const string expected = "Title: T\nContent: C\n\n\nTRUNCATED";
        Assert.Equal(expected, Fetch("T", "C\n", [new string('L', 20)], displayBytes: 34, maxLines: 5));
        Assert.Equal(31, Encoding.UTF8.GetByteCount(expected));
        Assert.Equal(5, expected.Split('\n').Length);
    }

    [Fact]
    public void Search_OmissionOnly_RetainedFinalEmptyLineAndSeparatorAreDistinct()
    {
        var row = new WebToolRenderer.SearchRow("T", "U", "C\n");
        Assert.Equal("Title: T\nURL: U\nContent: C\n\n\nRESULTS-OMITTED",
            WebToolRenderer.Search([row], true, 65536));
    }

    [Fact]
    public void MessageGrowth_2048LinesTinyCap_RetainsOnlyBoundedPrefixAndCountsEverySourceLine()
    {
        var value = string.Join("\n", Enumerable.Repeat("x", 2048));
        var probe = WebToolRenderer.MeasureMessage(value, displayBytes: 19, maxLines: 100);
        Assert.Equal("x\nx\nx\nx\n\nTRUNCATED", probe.Output);
        Assert.Equal(4, probe.RetainedLines);
        Assert.Equal(7, probe.RetainedUtf8Bytes);
        Assert.Equal(2048, probe.SourceLines);
        var retainedLines = probe.Output.Split("\n\nTRUNCATED", StringSplitOptions.None)[0].Split('\n');
        Assert.Equal(Enumerable.Repeat("x", 4), retainedLines);
        Assert.Equal(retainedLines.Length, probe.RetainedLines);
        Assert.Equal(Encoding.UTF8.GetByteCount(string.Join("\n", retainedLines)), probe.RetainedUtf8Bytes);

        var large = string.Join("\n", Enumerable.Repeat("x", 4096));
        var largeProbe = WebToolRenderer.MeasureMessage(large, displayBytes: 19, maxLines: 100);
        Assert.Equal(probe with { SourceLines = 4096 }, largeProbe);
        Assert.Equal(probe.RetainedLines, largeProbe.RetainedLines);
        Assert.Equal(probe.RetainedUtf8Bytes, largeProbe.RetainedUtf8Bytes);

        // This nonzero complete-source control must grow: it prevents a broken probe or a renderer
        // that always returns the same four lines from satisfying the bounded-retention assertions.
        const string controlSource = "x\nx\nx\nx";
        var control = WebToolRenderer.MeasureMessage(controlSource, displayBytes: 19, maxLines: 100);
        Assert.Equal(controlSource, control.Output);
        Assert.Equal(4, control.RetainedLines);
        Assert.Equal(7, control.RetainedUtf8Bytes);
        Assert.Equal(4, control.SourceLines);
        Assert.DoesNotContain("TRUNCATED", control.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void SmallInputOracle_SearchAndFetch_MatchIndependentCompleteLineSuffixModel()
    {
        var cases = 0;
        foreach (var value in new[] { "", "C", "C\n", "C\n\nD", "é\r\nZ" })
        foreach (var cap in new[] { 26, 27, 30, 34, 39, 48, 64 })
        foreach (var maxLines in new[] { 1, 2, 3, 5, 8 })
        {
            foreach (var links in new[] { Array.Empty<string>(), new[] { "L" }, new[] { new string('L', 40) } })
            {
                var expected = OracleFetch("T", value, links, cap, maxLines);
                var actual = WebToolRenderer.Fetch("T", value, links, cap, maxLines);
                Assert.True(expected == actual, $"fetch value={value.Replace("\r", "\\r").Replace("\n", "\\n")} cap={cap} lines={maxLines} links={links.Length}: expected [{expected.Replace("\n", "\\n")}] actual [{actual.Replace("\n", "\\n")}]");
                cases++;
            }

            var searchRow = new WebToolRenderer.SearchRow("T", "U", value);
            foreach (var omission in new[] { false, true })
            {
                var expectedSearch = OracleSearch(searchRow, omission, cap);
                var actualSearch = WebToolRenderer.Search([searchRow], omission, cap);
                Assert.True(expectedSearch == actualSearch, $"search cap={cap} omission={omission}: expected [{expectedSearch.Replace("\n", "\\n")}] actual [{actualSearch.Replace("\n", "\\n")}]");
                cases++;
            }
        }
        Assert.Equal(875, cases);
    }

    [Fact]
    public void LineRenderer_AfterPrefixFull_DoesNotAllocateDiscardedLineSubstrings()
    {
        var renderer = WebToolRenderer.CreateFetch(OllamaWebTools.MinimumDisplayBytes, 100);
        renderer.AddField("Title: ", new string('T', 100));
        var value = string.Join("\n", Enumerable.Repeat(new string('L', 2048), 64));
        renderer.AddField(null, value); // establish the full-prefix state before measuring
        var before = GC.GetAllocatedBytesForCurrentThread();
        renderer.AddField(null, value);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal("TRUNCATED", renderer.Complete());
        Assert.Equal(129, renderer.SourceLineCount);
    }

    [Fact]
    public void LineRenderer_FirstOversizedLine_DoesNotAllocateLineOrPrefixedCopy()
    {
        var value = new string('T', 1_000_000);
        var renderer = WebToolRenderer.CreateFetch(34, 100);
        var before = GC.GetAllocatedBytesForCurrentThread();
        renderer.AddField("Title: ", value);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 1024, $"First oversized line allocated {allocated} bytes.");
        Assert.Equal("TRUNCATED", renderer.Complete());
        Assert.Equal(0, renderer.RetainedLineCount);
        Assert.Equal(0, renderer.RetainedUtf8Bytes);
        Assert.Equal(1, renderer.SourceLineCount);
    }

    [Fact]
    public async Task RegisteredFetch_MatchesIndependentCompleteLinePrefixOracle()
    {
        var cases = 0;
        foreach (var content in new[] { "", "C", "C\n", "C\n\nD", "é\r\nZ" })
        foreach (var links in new[]
                 {
                     Array.Empty<string>(), new[] { "L" }, new[] { new string('L', 100), "L" },
                     new[] { "L1\nL2", "L3" },
                 })
        foreach (var cap in new[] { 34, 35, 42, 43, 48, 64, 65, 90 })
        foreach (var maxLines in new[] { 1, 2, 3, 5, 10 })
        {
            var body = JsonSerializer.Serialize(new { title = "T", content, links });
            var tools = OllamaWebToolsTestHarness.Tools(
                OllamaWebClientTestHarness.FetchOk(body), displayBytes: cap);
            var tool = Assert.IsAssignableFrom<Microsoft.Extensions.AI.AIFunction>(tools.Tools.Single(t => t.Name == "web_fetch"));
            var result = await tool.InvokeAsync(new Microsoft.Extensions.AI.AIFunctionArguments(
                new Dictionary<string, object?>
                {
                    ["url"] = "https://page.example.test",
                    ["max_lines"] = maxLines,
                }), TestContext.Current.CancellationToken);
            var json = Assert.IsType<JsonElement>(result);
            var actual = json.GetString();
            var expected = OracleFetch("T", content, links, cap, maxLines);
            Assert.True(expected == actual,
                $"content={content.Replace("\r", "\\r").Replace("\n", "\\n")} cap={cap} lines={maxLines} links={links.Length}: expected [{expected.Replace("\n", "\\n")}] actual [{actual?.Replace("\n", "\\n")}]");
            cases++;
        }
        Assert.Equal(800, cases);
    }

    [Fact]
    public async Task RegisteredFetch_ExactOversizedAndMultilineLinkCases_PreserveNoticeAndFittingLines()
    {
        var exact = await InvokeRegisteredFetch("T", "C", [new string('L', 100), "L"], 64, 10);
        Assert.Equal("Title: T\nContent: C\nLinks:\n\nTRUNCATED", exact);
        var multiline = await InvokeRegisteredFetch("T", "C", ["L1\n" + new string('L', 100), "L3"], 64, 10);
        Assert.Equal("Title: T\nContent: C\nLinks:\nL1\n\nTRUNCATED", multiline);
        Assert.DoesNotContain("L2", multiline, StringComparison.Ordinal);
        Assert.DoesNotContain("L3", multiline, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RegisteredSearch_OmissionSuffixBoundaries_RetainLongestPrefixAt41And42()
    {
        const string full = "Title: T\nURL: U\nContent: C\n\nRESULTS-OMITTED";
        Assert.Equal(43, Encoding.UTF8.GetByteCount(full));
        foreach (var cap in new[] { 41, 42, 43 })
        {
            var tools = OllamaWebToolsTestHarness.Tools(OllamaWebClientTestHarness.SearchOk(
                "[{\"title\":\"T\",\"url\":\"U\",\"content\":\"C\"},{\"title\":\"later\"}]"), displayBytes: cap);
            var tool = Assert.IsAssignableFrom<Microsoft.Extensions.AI.AIFunction>(tools.Tools.Single(t => t.Name == "web_search"));
            var result = await tool.InvokeAsync(new Microsoft.Extensions.AI.AIFunctionArguments(
                new Dictionary<string, object?> { ["query"] = "q", ["max_results"] = 1 }),
                TestContext.Current.CancellationToken);
            var actual = Assert.IsType<JsonElement>(result).GetString();
            var expected = OracleSearch(new WebToolRenderer.SearchRow("T", "U", "C"), true, cap);
            Assert.Equal(expected, actual);
        }
        Assert.Equal("Title: T\n\nRESULTS-OMITTED\n\nTRUNCATED",
            OracleSearch(new WebToolRenderer.SearchRow("T", "U", "C"), true, 42));
        Assert.Equal(36, Encoding.UTF8.GetByteCount("Title: T\n\nRESULTS-OMITTED\n\nTRUNCATED"));
        Assert.Equal(full, OracleSearch(new WebToolRenderer.SearchRow("T", "U", "C"), true, 43));
    }

    private static async Task<string?> InvokeRegisteredFetch(
        string title, string content, string[] links, int cap, int maxLines)
    {
        var tools = OllamaWebToolsTestHarness.Tools(OllamaWebClientTestHarness.FetchOk(
            JsonSerializer.Serialize(new { title, content, links })), displayBytes: cap);
        var tool = Assert.IsAssignableFrom<Microsoft.Extensions.AI.AIFunction>(tools.Tools.Single(t => t.Name == "web_fetch"));
        var result = await tool.InvokeAsync(new Microsoft.Extensions.AI.AIFunctionArguments(
            new Dictionary<string, object?> { ["url"] = "https://page.example.test", ["max_lines"] = maxLines }),
            TestContext.Current.CancellationToken);
        return Assert.IsType<JsonElement>(result).GetString();
    }

    private static string OracleFetch(string title, string content, string[] links, int cap, int maxLines)
    {
        var lines = new List<string>();
        AddOracleField(lines, "Title: ", title);
        AddOracleField(lines, "Content: ", content);
        if (links.Length != 0)
        {
            lines.Add("Links:");
            foreach (var link in links) AddOracleField(lines, null, link);
        }
        return Oracle(lines, omission: false, cap, maxLines);
    }

    private static string OracleSearch(WebToolRenderer.SearchRow row, bool omission, int cap)
    {
        var lines = new List<string>();
        AddOracleField(lines, "Title: ", row.Title);
        AddOracleField(lines, "URL: ", row.Url);
        AddOracleField(lines, "Content: ", row.Content);
        return Oracle(lines, omission, cap, int.MaxValue);
    }

    private static string Oracle(List<string> source, bool omission, int cap, int maxLines)
    {
        for (var count = source.Count; count >= 0; count--)
        {
            var truncated = count != source.Count;
            var result = source.Take(count).ToList();
            if (count != 0 && (omission || truncated)) result.Add(string.Empty);
            if (omission) result.Add("RESULTS-OMITTED");
            if (omission && truncated) result.Add(string.Empty);
            if (truncated) result.Add("TRUNCATED");
            if (result.Count <= maxLines && Encoding.UTF8.GetByteCount(string.Join("\n", result)) <= cap)
                return string.Join("\n", result);
        }
        throw new InvalidOperationException("Minimum literal table must make suffix fit.");
    }

    private static void AddOracleField(List<string> lines, string? prefix, string value)
    {
        var split = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        lines.Add((prefix ?? string.Empty) + split[0]);
        lines.AddRange(split.Skip(1));
    }

    [Fact]
    public void LiteralTable_IsExhaustiveAndMinimumIsExactMaximum()
    {
        var expected = new[]
        {
            WebToolErrorMessages.Validation,
            WebToolErrorMessages.CredentialUnavailable,
            WebToolErrorMessages.HttpFailure,
            WebToolErrorMessages.TransportFailure,
            WebToolErrorMessages.MalformedResponse,
            WebToolErrorMessages.ResponseTooLarge,
            WebToolErrorMessages.Timeout,
            "Tool request failed.",
            "Unexpected tool failure.",
            "Tool output transformation failed.",
            "No results found.",
            "Empty page.",
            "Title: ",
            "Content: ",
            "Links:",
            "URL: ",
            "RESULTS-OMITTED",
            "TRUNCATED",
            "RESULTS-OMITTED\n\nTRUNCATED",
        };
        Assert.Equal(expected.OrderBy(x => x, StringComparer.Ordinal),
            WebToolDisplayLiterals.All.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(expected.Max(Encoding.UTF8.GetByteCount), WebToolDisplayLiterals.MinimumDisplayBytes);
    }

    private static string Fetch(
        string title,
        string content,
        string[] links,
        int displayBytes = 65536,
        int maxLines = 100) =>
        WebToolRenderer.Fetch(title, content, links, displayBytes, maxLines);
}
