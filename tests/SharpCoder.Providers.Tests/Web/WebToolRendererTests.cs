using System.Text;
using SharpCoder.Providers.Web;

namespace SharpCoder.Providers.Tests.Web;

/// <summary>Direct logical-line and UTF-8 renderer contracts, independent of HTTP and transforms.</summary>
public sealed class WebToolRendererTests
{
    private static readonly WebToolRenderer.SearchRow Row = new("T", "U", "C");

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
        var full = Fetch("é", "C", [], displayBytes: 100);
        var byteCount = Encoding.UTF8.GetByteCount(full);
        for (var cap = OllamaWebTools.MinimumDisplayBytes; cap <= byteCount + 2; cap++)
        {
            var output = Fetch("é", "C", [], displayBytes: cap);
            Assert.True(Encoding.UTF8.GetByteCount(output) <= cap);
            Assert.Equal(Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(output)), output);
            Assert.DoesNotContain("Title: ", output.Replace("Title: é", string.Empty), StringComparison.Ordinal);
        }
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
        Assert.Equal("Title: T\nContent: C\n\nTRUNCATED",
            Fetch("T", "C\n", [new string('L', 20)], displayBytes: cap + 1));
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
        foreach (var content in new[] { "é\nC2\nC3", "C1\né\nC3", "C1\nC2\n😀" })
        {
            var full = Fetch("T", content, [], displayBytes: 1000);
            for (var cap = OllamaWebTools.MinimumDisplayBytes; cap < Encoding.UTF8.GetByteCount(full); cap++)
            {
                var output = Fetch("T", content, [], displayBytes: cap);
                Assert.True(Encoding.UTF8.GetByteCount(output) <= cap);
                Assert.True(output == "TRUNCATED" || output.EndsWith("\n\nTRUNCATED", StringComparison.Ordinal));
                var prefix = output[..^"\n\nTRUNCATED".Length];
                if (output != "TRUNCATED") Assert.StartsWith(prefix + "\n", full, StringComparison.Ordinal);
            }
        }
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
