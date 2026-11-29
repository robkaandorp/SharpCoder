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

    internal static LineRenderer CreateSearch(bool resultsOmitted, int displayBytes) =>
        new(displayBytes, int.MaxValue, resultsOmitted);

    internal static LineRenderer CreateFetch(int displayBytes, int maxLines) =>
        new(displayBytes, maxLines, omission: false);

    internal static string Search(IReadOnlyList<SearchRow> rows, bool resultsOmitted, int displayBytes)
    {
        var state = CreateSearch(resultsOmitted, displayBytes);
        for (var i = 0; i < rows.Count; i++)
        {
            if (i != 0) state.Add(string.Empty);
            state.AddField(WebToolDisplayLiterals.TitlePrefix, rows[i].Title);
            state.AddField(WebToolDisplayLiterals.UrlPrefix, rows[i].Url);
            state.AddField(WebToolDisplayLiterals.ContentPrefix, rows[i].Content);
        }
        return state.Complete();
    }

    internal static string Fetch(
        string title,
        string content,
        IReadOnlyList<string> links,
        int displayBytes,
        int maxLines)
    {
        var state = CreateFetch(displayBytes, maxLines);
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
        var state = new LineRenderer(displayBytes, maxLines, omission: false);
        state.AddField(prefix: null, value);
        return state.Complete();
    }

    internal static RenderProbe MeasureMessage(string value, int displayBytes, int maxLines)
    {
        var state = new LineRenderer(displayBytes, maxLines, omission: false);
        state.AddField(prefix: null, value);
        var output = state.Complete();
        return new RenderProbe(output, state.RetainedLineCount, state.RetainedUtf8Bytes, state.SourceLineCount);
    }

    internal sealed record RenderProbe(string Output, int RetainedLines, int RetainedUtf8Bytes, int SourceLines);

    /// <summary>
    /// Consumes transformed fields immediately. Only a fitting logical-line prefix is retained;
    /// later fields are still consumed after the prefix is full, but their lines are discarded.
    /// </summary>
    internal sealed class LineRenderer
    {
        private readonly int _displayBytes;
        private readonly int _maxLines;
        private readonly bool _omission;
        private readonly List<string> _retained = [];
        private int _contentBytes;
        private int _sourceCount;
        private bool _sourceOverflow;

        internal LineRenderer(int displayBytes, int maxLines, bool omission)
        {
            _displayBytes = displayBytes;
            _maxLines = maxLines;
            _omission = omission;
        }

        internal void AddField(string? prefix, string value)
        {
            var start = 0;
            var first = true;
            for (var index = 0; index <= value.Length; index++)
            {
                if (index != value.Length && value[index] != '\r' && value[index] != '\n') continue;
                var length = index - start;
                _sourceCount = SaturatingIncrement(_sourceCount);
                if (!_sourceOverflow)
                {
                    // Fit-check spans before materializing either the first oversized logical line
                    // or its prefixed copy. The running budget already includes any joining LF.
                    var line = value.AsSpan(start, length);
                    var hasPrefix = first && prefix is not null;
                    var joiningLf = _retained.Count == 0 ? 0 : 1;
                    var available = _displayBytes - _contentBytes - joiningLf;
                    var prefixBytes = hasPrefix ? Encoding.UTF8.GetByteCount(prefix!) : 0;
                    if (_retained.Count >= _maxLines || prefixBytes > available ||
                        Encoding.UTF8.GetByteCount(line) > available - prefixBytes)
                    {
                        _sourceOverflow = true;
                    }
                    else
                    {
                        Add(hasPrefix ? prefix + line.ToString() : line.ToString(), countSource: false);
                    }
                }
                first = false;
                if (index == value.Length) break;
                if (value[index] == '\r' && index + 1 < value.Length && value[index + 1] == '\n') index++;
                start = index + 1;
            }
        }

        internal void Add(string line) => Add(line, countSource: true);

        private void Add(string line, bool countSource)
        {
            if (countSource) _sourceCount = SaturatingIncrement(_sourceCount);
            if (_sourceOverflow) return;
            var joiningLf = _retained.Count == 0 ? 0 : 1;
            var lineBytes = Utf8(line);
            // Retain the complete source-so-far without speculatively reserving an omission
            // suffix: that reservation can reject a title which fits with both notices. Complete()
            // first checks omission-only, then performs exact longest-prefix backtracking if the
            // additional truncation notice is needed.
            if (_retained.Count >= _maxLines ||
                lineBytes > _displayBytes - _contentBytes - joiningLf)
            {
                _sourceOverflow = true;
                return;
            }
            _retained.Add(line);
            _contentBytes += joiningLf + lineBytes;
        }

        internal int RetainedLineCount => _retained.Count;

        internal int SourceLineCount => _sourceCount;

        internal int RetainedUtf8Bytes => _contentBytes;

        internal string Complete()
        {
            var truncated = _sourceOverflow;
            if (!Fits(truncated)) truncated = true;
            while (!Fits(truncated))
            {
                if (_retained.Count == 0)
                    throw new InvalidOperationException("The literal table guarantees that the notices fit.");
                RemoveLast();
            }
            return Join(truncated);
        }

        private bool Fits(bool truncated)
        {
            var contentRetained = _retained.Count != 0;
            return _retained.Count <= _maxLines - SuffixLines(contentRetained, truncated) &&
                   _contentBytes <= _displayBytes - SuffixBytes(contentRetained, truncated);
        }

        private string Join(bool truncated)
        {
            if (!_omission && !truncated) return string.Join("\n", _retained);
            var suffixLines = SuffixLines(_retained.Count != 0, truncated);
            var result = new string[_retained.Count + suffixLines];
            _retained.CopyTo(result);
            var index = _retained.Count;
            if (_retained.Count != 0) result[index++] = string.Empty;
            if (_omission) result[index++] = WebToolDisplayLiterals.ResultsOmitted;
            if (_omission && truncated) result[index++] = string.Empty;
            if (truncated) result[index] = WebToolDisplayLiterals.Truncated;
            return string.Join("\n", result);
        }

        private void RemoveLast()
        {
            var index = _retained.Count - 1;
            _contentBytes -= Utf8(_retained[index]) + (index == 0 ? 0 : 1);
            _retained.RemoveAt(index);
        }

        private int SuffixLines(bool contentRetained, bool truncated) =>
            ((_omission || truncated) && contentRetained ? 1 : 0) +
            (_omission ? 1 : 0) + (_omission && truncated ? 1 : 0) + (truncated ? 1 : 0);

        private int SuffixBytes(bool contentRetained, bool truncated)
        {
            // Count the exact suffix's own joining LFs, not one LF per suffix array slot. With
            // omission-only and retained content, the separator and RESULTS-OMITTED each need one
            // joining LF; without content, a final separator has no following line to join.
            var bytes = contentRetained && (_omission || truncated) ? 1 : 0;
            if (_omission && contentRetained) bytes += 1; // separator joins RESULTS-OMITTED.
            if (_omission) bytes += Utf8(WebToolDisplayLiterals.ResultsOmitted);
            if (_omission && truncated) bytes += 1; // RESULTS-OMITTED joins the second separator.
            if (truncated) bytes += 1 + Utf8(WebToolDisplayLiterals.Truncated);
            return bytes;
        }

        private static int SaturatingIncrement(int value) => value == int.MaxValue ? value : value + 1;
    }

    private static int Utf8(string value) => Encoding.UTF8.GetByteCount(value);
}
