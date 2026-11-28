using System.Text;

namespace SharpCoder.Providers.Web;

/// <summary>
/// Incrementally bounded logical-line renderer. All field values have already been transformed.
/// </summary>
internal static class WebToolRenderer
{
    internal sealed record SearchRow(string Title, string Url, string Content);

    internal static string Message(string value, int displayBytes, int maxLines = int.MaxValue) =>
        RenderOne(value, displayBytes, maxLines);

    internal static string Search(IReadOnlyList<SearchRow> rows, bool resultsOmitted, int displayBytes)
    {
        var metrics = new SourceMetrics();
        for (var i = 0; i < rows.Count; i++)
        {
            if (i != 0) metrics.Add(string.Empty);
            metrics.AddField(WebToolDisplayLiterals.TitlePrefix, rows[i].Title);
            metrics.AddField(WebToolDisplayLiterals.UrlPrefix, rows[i].Url);
            metrics.AddField(WebToolDisplayLiterals.ContentPrefix, rows[i].Content);
        }
        var state = new RenderState(displayBytes, int.MaxValue, resultsOmitted, metrics.Lines, metrics.Bytes);
        for (var i = 0; i < rows.Count; i++)
        {
            if (i != 0) state.Add(string.Empty);
            state.AddField(WebToolDisplayLiterals.TitlePrefix, rows[i].Title);
            state.AddField(WebToolDisplayLiterals.UrlPrefix, rows[i].Url);
            state.AddField(WebToolDisplayLiterals.ContentPrefix, rows[i].Content);
        }
        return state.Complete();
    }

    internal static FetchPlan PlanFetch(string title, string content, int displayBytes, int maxLines) => new(title, content, displayBytes, maxLines);

    internal sealed class FetchPlan
    {
        private readonly string _title;
        private readonly string _content;
        private readonly int _displayBytes;
        private readonly int _maxLines;
        private readonly SourceMetrics _metrics = new();
        private readonly List<string> _candidateLinks = [];
        private int _candidateBytes;
        private int _candidateLines;
        private bool _hasLinks;

        internal FetchPlan(string title, string content, int displayBytes, int maxLines)
        {
            _title = title;
            _content = content;
            _displayBytes = displayBytes;
            _maxLines = maxLines;
            _metrics.AddField(WebToolDisplayLiterals.TitlePrefix, title);
            _metrics.AddField(WebToolDisplayLiterals.ContentPrefix, content);
        }

        internal void AddLink(string link)
        {
            if (!_hasLinks)
            {
                _hasLinks = true;
                _metrics.Add(WebToolDisplayLiterals.LinksHeading);
            }
            _metrics.AddField(null, link);
            var bytes = FieldBytes(null, link);
            if (_candidateBytes + bytes <= Math.Max(0, _displayBytes - Utf8(WebToolDisplayLiterals.Truncated) - 2) && _candidateLines + LogicalLines(link) <= Math.Max(0, _maxLines - 2))
            {
                _candidateLinks.Add(link);
                _candidateBytes += bytes;
                _candidateLines += LogicalLines(link);
            }
        }

        internal string Render()
        {
            var state = new RenderState(_displayBytes, _maxLines, omission: false, _metrics.Lines, _metrics.Bytes);
            state.AddField(WebToolDisplayLiterals.TitlePrefix, _title);
            state.AddField(WebToolDisplayLiterals.ContentPrefix, _content);
            if (_hasLinks) state.Add(WebToolDisplayLiterals.LinksHeading);
            foreach (var link in _candidateLinks) state.AddField(null, link);
            return state.Complete();
        }
    }

    internal static string Fetch(
        string title,
        string content,
        IReadOnlyList<string> links,
        int displayBytes,
        int maxLines)
    {
        var metrics = new SourceMetrics();
        metrics.AddField(WebToolDisplayLiterals.TitlePrefix, title);
        metrics.AddField(WebToolDisplayLiterals.ContentPrefix, content);
        if (links.Count != 0)
        {
            metrics.Add(WebToolDisplayLiterals.LinksHeading);
            foreach (var link in links) metrics.AddField(prefix: null, link);
        }
        var state = new RenderState(displayBytes, maxLines, omission: false, metrics.Lines, metrics.Bytes);
        state.AddField(WebToolDisplayLiterals.TitlePrefix, title);
        state.AddField(WebToolDisplayLiterals.ContentPrefix, content);
        if (links.Count != 0)
        {
            state.Add(WebToolDisplayLiterals.LinksHeading);
            foreach (var link in links) state.AddField(prefix: null, link);
        }
        return state.Complete();
    }

    private static string RenderOne(string value, int displayBytes, int maxLines)
    {
        var state = new RenderState(displayBytes, maxLines, omission: false, LogicalLines(value), FieldBytes(prefix: null, value));
        state.AddField(prefix: null, value);
        return state.Complete();
    }

    internal static RenderProbe MeasureMessage(string value, int displayBytes, int maxLines)
    {
        var state = new RenderState(displayBytes, maxLines, omission: false, LogicalLines(value), FieldBytes(prefix: null, value));
        state.AddField(prefix: null, value);
        var output = state.Complete();
        return new RenderProbe(output, state.RetainedLineCount, state.RetainedUtf8Bytes, state.SourceLineCount);
    }

    internal sealed record RenderProbe(string Output, int RetainedLines, int RetainedUtf8Bytes, int SourceLines);

    private static int LogicalLines(string value)
    {
        var metrics = new SourceMetrics();
        metrics.AddField(null, value);
        return metrics.Lines;
    }

    private static int FieldBytes(string? prefix, string value)
    {
        var metrics = new SourceMetrics();
        metrics.AddField(prefix, value);
        return metrics.Bytes;
    }

    private sealed class SourceMetrics
    {
        internal int Lines { get; private set; }
        internal int Bytes { get; private set; }

        internal void AddField(string? prefix, string value)
        {
            var start = 0;
            var first = true;
            for (var index = 0; index <= value.Length; index++)
            {
                if (index != value.Length && value[index] != '\r' && value[index] != '\n') continue;
                var line = value[start..index];
                Add(first && prefix is not null ? prefix + line : line);
                first = false;
                if (index == value.Length) break;
                if (value[index] == '\r' && index + 1 < value.Length && value[index + 1] == '\n') index++;
                start = index + 1;
            }
        }

        internal void Add(string line)
        {
            if (Lines != 0) Bytes++;
            Lines++;
            Bytes += Utf8(line);
        }
    }

    private sealed class RenderState
    {
        private readonly int _displayBytes;
        private readonly int _maxLines;
        private readonly bool _omission;
        private bool _completeSourceFits;
        private readonly int _expectedSourceLines;
        private int ExpectedSourceLines => _expectedSourceLines;
        private readonly List<string> _retained = [];
        private int _contentBytes;
        private int _sourceCount;
        private bool _truncated;

        internal RenderState(int displayBytes, int maxLines, bool omission, int expectedSourceLines, int sourceBytes)
        {
            _displayBytes = displayBytes;
            _maxLines = maxLines;
            _omission = omission;
            _expectedSourceLines = expectedSourceLines;
            var completeSuffixBytes = omission
                ? 1 + Utf8(WebToolDisplayLiterals.ResultsOmitted)
                : 0;
            _completeSourceFits = expectedSourceLines + (omission ? 2 : 0) <= maxLines &&
                                  sourceBytes + completeSuffixBytes <= displayBytes;
        }

        internal void AddField(string? prefix, string value)
        {
            var start = 0;
            var first = true;
            for (var index = 0; index <= value.Length; index++)
            {
                if (index != value.Length && value[index] != '\r' && value[index] != '\n') continue;
                var line = value[start..index];
                Add(first && prefix is not null ? prefix + line : line);
                first = false;
                if (index == value.Length) break;
                if (value[index] == '\r' && index + 1 < value.Length && value[index + 1] == '\n') index++;
                start = index + 1;
            }
        }

        internal void Add(string line)
        {
            _sourceCount++;
            if (_truncated) return;
            if (_completeSourceFits)
            {
                _retained.Add(line);
                _contentBytes += (_retained.Count == 1 ? 0 : 1) + Utf8(line);
                return;
            }

            var joiningLf = _retained.Count == 0 ? 0 : 1;
            var lineBytes = Utf8(line);
            var completeFit = _sourceCount == ExpectedSourceLines &&
                              _retained.Count + 1 + SuffixLines(contentRetained: true, truncated: false) <= _maxLines &&
                              _contentBytes + joiningLf + lineBytes + SuffixBytes(contentRetained: true, truncated: false) <= _displayBytes;
            var truncatedFit = _retained.Count + 1 + SuffixLines(contentRetained: true, truncated: true) <= _maxLines &&
                               _contentBytes + joiningLf + lineBytes + SuffixBytes(contentRetained: true, truncated: true) <= _displayBytes;
            if (!completeFit && !truncatedFit)
            {
                _truncated = true;
                return;
            }

            _retained.Add(line);
            _contentBytes += joiningLf + lineBytes;
        }

        internal int RetainedLineCount => _retained.Count;

        internal int RetainedUtf8Bytes => _contentBytes;

        internal int SourceLineCount => _sourceCount;

        internal string Complete()
        {
            if (!_truncated && !_omission) return string.Join("\n", _retained);

            // The separator is a distinct logical line even when the retained source ends empty.
            var suffixLines = SuffixLines(_retained.Count != 0, _truncated);
            var suffixBytes = SuffixBytes(_retained.Count != 0, _truncated);
            if (_retained.Count + suffixLines > _maxLines || _contentBytes + suffixBytes > _displayBytes)
            {
                // Add() reserves the full suffix, so this is defensive rather than a copying loop.
                _truncated = true;
                _retained.Clear();
                _contentBytes = 0;
                suffixLines = SuffixLines(contentRetained: false, truncated: true);
                suffixBytes = SuffixBytes(contentRetained: false, truncated: true);
            }

            var result = new string[_retained.Count + suffixLines];
            _retained.CopyTo(result);
            var index = _retained.Count;
            if (_retained.Count != 0) result[index++] = string.Empty;
            if (_omission) result[index++] = WebToolDisplayLiterals.ResultsOmitted;
            if (_omission && _truncated) result[index++] = string.Empty;
            if (_truncated) result[index] = WebToolDisplayLiterals.Truncated;
            return string.Join("\n", result);
        }

        private int SuffixLines(bool contentRetained, bool truncated)
        {
            var count = contentRetained ? 1 : 0;
            if (_omission) count++;
            if (_omission && truncated) count++;
            if (truncated) count++;
            return count;
        }

        private int SuffixBytes(bool contentRetained, bool truncated)
        {
            // Every suffix line, including the independent separator, has one joining LF when it
            // follows retained content; an empty source line never substitutes for that separator.
            if (!_omission && !truncated) return 0;
            var suffixCount = (contentRetained ? 1 : 0) + (_omission ? 1 : 0) +
                              (_omission && truncated ? 1 : 0) + (truncated ? 1 : 0);
            var bytes = 0;
            if (_omission) bytes += Utf8(WebToolDisplayLiterals.ResultsOmitted);
            if (truncated) bytes += Utf8(WebToolDisplayLiterals.Truncated);
            bytes += suffixCount; // every suffix line has exactly one joining LF, including separator
            return bytes;
        }
    }

    private static int Utf8(string value) => Encoding.UTF8.GetByteCount(value);
}
