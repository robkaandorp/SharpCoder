using System.Text;

namespace SharpCoder.Providers.Web;

/// <summary>Bounded logical-line renderer. All field values have already been transformed.</summary>
internal static class WebToolRenderer
{
    internal sealed record SearchRow(string Title, string Url, string Content);

    internal static string Message(string value, int displayBytes) =>
        Render(Split(value), displayBytes, int.MaxValue, omission: false);

    internal static string Search(IReadOnlyList<SearchRow> rows, bool resultsOmitted, int displayBytes)
    {
        var lines = new List<string>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (i != 0) lines.Add(string.Empty);
            AddField(lines, WebToolDisplayLiterals.TitlePrefix, rows[i].Title);
            AddField(lines, WebToolDisplayLiterals.UrlPrefix, rows[i].Url);
            AddField(lines, WebToolDisplayLiterals.ContentPrefix, rows[i].Content);
        }
        return Render(lines, displayBytes, int.MaxValue, resultsOmitted);
    }

    internal static string Fetch(
        string title,
        string content,
        IReadOnlyList<string> links,
        int displayBytes,
        int maxLines)
    {
        var lines = new List<string>();
        AddField(lines, WebToolDisplayLiterals.TitlePrefix, title);
        AddField(lines, WebToolDisplayLiterals.ContentPrefix, content);
        if (links.Count != 0)
        {
            lines.Add(WebToolDisplayLiterals.LinksHeading);
            foreach (var link in links) lines.AddRange(Split(link));
        }
        return Render(lines, displayBytes, maxLines, omission: false);
    }

    private static void AddField(List<string> lines, string prefix, string value)
    {
        var split = Split(value);
        lines.Add(prefix + split[0]);
        for (var i = 1; i < split.Count; i++) lines.Add(split[i]);
    }

    private static List<string> Split(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n').ToList();

    private static string Render(List<string> source, int displayBytes, int maxLines, bool omission)
    {
        // First try every source line with only the notices that are actually required. An exact
        // complete fit must not pay for an unused TRUNCATED notice.
        var omissionSuffix = omission
            ? new List<string> { WebToolDisplayLiterals.ResultsOmitted }
            : [];
        if (Fits(source, omissionSuffix, displayBytes, maxLines))
            return JoinWithSuffix(source, omissionSuffix);

        // Truncation is now certain. Backtrack to the longest source prefix that fits TOGETHER with
        // the final suffix. Removing only complete lines preserves every joining LF and separator in
        // the exact string.Join serialization; the bounded suffix alone always fits by contract.
        var suffix = new List<string>();
        if (omission) suffix.Add(WebToolDisplayLiterals.ResultsOmitted);
        if (omission) suffix.Add(string.Empty);
        suffix.Add(WebToolDisplayLiterals.Truncated);

        var retained = new List<string>(source);
        while (!Fits(retained, suffix, displayBytes, maxLines))
            retained.RemoveAt(retained.Count - 1);
        return JoinWithSuffix(retained, suffix);
    }

    private static string JoinWithSuffix(List<string> retained, List<string> suffix)
    {
        var result = new List<string>(retained);
        if (result.Count != 0 && result[^1].Length != 0 && suffix.Count != 0) result.Add(string.Empty);
        result.AddRange(suffix);
        return string.Join("\n", result);
    }

    private static bool Fits(List<string> retained, List<string> suffix, int displayBytes, int maxLines)
    {
        var result = new List<string>(retained);
        if (result.Count != 0 && result[^1].Length != 0 && suffix.Count != 0) result.Add(string.Empty);
        result.AddRange(suffix);
        return result.Count <= maxLines && Utf8(string.Join("\n", result)) <= displayBytes;
    }

    private static int Utf8(string value) => Encoding.UTF8.GetByteCount(value);
}
