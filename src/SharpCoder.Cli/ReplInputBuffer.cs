using System;
using System.Collections.Generic;
using System.Text;

namespace SharpCoder.Cli;

/// <summary>
/// Editable REPL prompt buffer supporting cursor movement, word navigation/deletion, multiline
/// editing, and atomic compact placeholder tokens for multiline/large pastes and external-editor
/// results. Pure in-memory state with no console I/O so every edit operation is unit-testable.
/// </summary>
internal sealed class ReplInputBuffer
{
    /// <summary>
    /// Single-line pastes or editor results longer than this threshold collapse into a compact
    /// placeholder token; shorter single-line snippets stay inline for direct editing.
    /// </summary>
    internal const int InlineLengthThreshold = 200;

    internal sealed record PlaceholderToken(
        int Id,
        string Label,
        string Content,
        bool FromEditor);

    internal readonly record struct PlaceholderSpan(int Start, int Length);

    internal sealed record DisplayState(
        string Text,
        int CursorOffset,
        IReadOnlyList<PlaceholderSpan> PlaceholderSpans);

    private readonly struct Element
    {
        public char Char { get; }
        public PlaceholderToken? Token { get; }
        public bool IsToken => Token is not null;

        public Element(char ch)
        {
            Char = ch;
            Token = null;
        }

        public Element(PlaceholderToken token)
        {
            Char = '\0';
            Token = token;
        }
    }

    private readonly List<Element> _elements = [];
    private int _nextPasteId = 1;

    /// <summary>Logical cursor index in <c>[0..Count]</c>, where each placeholder counts as one atom.</summary>
    public int CursorIndex { get; private set; }

    /// <summary>Total number of elements (characters plus placeholder atoms) in the buffer.</summary>
    public int Count => _elements.Count;

    /// <summary>True when the buffer contains no characters or placeholder atoms.</summary>
    public bool IsEmpty => _elements.Count == 0;

    /// <summary>Normalizes line endings to <c>\n</c>.</summary>
    internal static string NormalizeLineEndings(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        return text.Replace("\r\n", "\n", StringComparison.Ordinal)
                   .Replace('\r', '\n');
    }

    /// <summary>Inserts plain editable text at the cursor, normalizing line endings to <c>\n</c>.</summary>
    public void InsertText(string text)
    {
        var normalized = NormalizeLineEndings(text);
        if (normalized.Length == 0)
            return;

        for (var i = 0; i < normalized.Length; i++)
        {
            _elements.Insert(CursorIndex, new Element(normalized[i]));
            CursorIndex++;
        }
    }

    /// <summary>Inserts one literal character at the cursor.</summary>
    public void InsertChar(char ch)
    {
        if (ch == '\r')
            ch = '\n';
        _elements.Insert(CursorIndex, new Element(ch));
        CursorIndex++;
    }

    /// <summary>Inserts a literal newline at the cursor.</summary>
    public void InsertNewline() => InsertChar('\n');

    /// <summary>
    /// Inserts pasted text at the cursor. Short single-line pastes stay inline as editable text;
    /// multiline or long pastes become an atomic compact placeholder such as
    /// <c>[Pasted text #1 +14 lines]</c>.
    /// </summary>
    public void InsertPaste(string content)
    {
        var normalized = NormalizeLineEndings(content);
        if (normalized.Length == 0)
            return;

        if (!ShouldCollapse(normalized))
        {
            InsertText(normalized);
            return;
        }

        var id = _nextPasteId++;
        var label = FormatPasteLabel(id, normalized);
        var token = new PlaceholderToken(id, label, normalized, FromEditor: false);
        _elements.Insert(CursorIndex, new Element(token));
        CursorIndex++;
    }

    /// <summary>
    /// Replaces the entire buffer with text returned from an external editor. Short single-line
    /// results load inline for direct editing; multiline or long results load as an atomic
    /// <c>[Edited text +N lines]</c> placeholder so the user can review, add context, re-open with
    /// <c>Ctrl+E</c>, or press Enter to submit.
    /// </summary>
    public void SetFromEditor(string content)
    {
        var normalized = NormalizeLineEndings(content);
        _elements.Clear();
        CursorIndex = 0;
        if (normalized.Length == 0)
            return;

        if (!ShouldCollapse(normalized))
        {
            InsertText(normalized);
            return;
        }

        var label = FormatEditorLabel(normalized);
        var token = new PlaceholderToken(0, label, normalized, FromEditor: true);
        _elements.Add(new Element(token));
        CursorIndex = 1;
    }

    /// <summary>Replaces the entire buffer with plain editable text (e.g. from prompt history).</summary>
    public void SetPlainText(string text)
    {
        _elements.Clear();
        CursorIndex = 0;
        if (!string.IsNullOrEmpty(text))
            InsertText(text);
    }

    /// <summary>Clears the entire buffer and resets the paste counter.</summary>
    public void Clear()
    {
        _elements.Clear();
        CursorIndex = 0;
        _nextPasteId = 1;
    }

    /// <summary>
    /// Expands all placeholder tokens into the complete text submitted to the agent or written to
    /// an external editor.
    /// </summary>
    public string Expand()
    {
        if (_elements.Count == 0)
            return string.Empty;

        var sb = new StringBuilder(_elements.Count);
        for (var i = 0; i < _elements.Count; i++)
        {
            var el = _elements[i];
            if (el.IsToken)
                sb.Append(el.Token!.Content);
            else
                sb.Append(el.Char);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Builds the compact display string (with placeholder labels), exact cursor offset into that
    /// string, and highlight spans for each placeholder pill.
    /// </summary>
    public DisplayState BuildDisplay()
    {
        var sb = new StringBuilder(_elements.Count + 32);
        var spans = new List<PlaceholderSpan>();
        var cursorOffset = 0;

        for (var i = 0; i < _elements.Count; i++)
        {
            if (i == CursorIndex)
                cursorOffset = sb.Length;

            var el = _elements[i];
            if (el.IsToken)
            {
                var start = sb.Length;
                var label = el.Token!.Label;
                sb.Append(label);
                spans.Add(new PlaceholderSpan(start, label.Length));
            }
            else
            {
                sb.Append(el.Char);
            }
        }

        if (CursorIndex >= _elements.Count)
            cursorOffset = sb.Length;

        return new DisplayState(sb.ToString(), cursorOffset, spans);
    }

    /// <summary>
    /// If the cursor is at the end of the buffer right after a plain <c>\</c> character (not an
    /// escaped <c>\\</c>), removes that backslash and inserts a newline. Returns true when handled.
    /// </summary>
    public bool TryContinueBackslashNewline()
    {
        if (CursorIndex != _elements.Count || CursorIndex == 0)
            return false;

        var prev = _elements[CursorIndex - 1];
        if (prev.IsToken || prev.Char != '\\')
            return false;

        _elements.RemoveAt(CursorIndex - 1);
        CursorIndex--;
        InsertNewline();
        return true;
    }

    public bool MoveLeft()
    {
        if (CursorIndex <= 0)
            return false;
        CursorIndex--;
        return true;
    }

    public bool MoveRight()
    {
        if (CursorIndex >= _elements.Count)
            return false;
        CursorIndex++;
        return true;
    }

    public bool MoveWordLeft()
    {
        if (CursorIndex <= 0)
            return false;

        var i = CursorIndex;
        // Skip any whitespace immediately to the left of the cursor.
        while (i > 0 && IsWhitespaceElement(_elements[i - 1]))
            i--;

        if (i == 0)
        {
            CursorIndex = 0;
            return true;
        }

        // A placeholder token is a single word atom.
        if (_elements[i - 1].IsToken)
        {
            CursorIndex = i - 1;
            return true;
        }

        var wordChar = IsWordChar(_elements[i - 1].Char);
        while (i > 0 && !_elements[i - 1].IsToken &&
               !IsWhitespaceElement(_elements[i - 1]) &&
               IsWordChar(_elements[i - 1].Char) == wordChar)
        {
            i--;
        }

        CursorIndex = i;
        return true;
    }

    public bool MoveWordRight()
    {
        if (CursorIndex >= _elements.Count)
            return false;

        var i = CursorIndex;
        // Skip whitespace at the cursor first.
        while (i < _elements.Count && IsWhitespaceElement(_elements[i]))
            i++;

        if (i >= _elements.Count)
        {
            CursorIndex = _elements.Count;
            return true;
        }

        if (_elements[i].IsToken)
        {
            CursorIndex = i + 1;
            return true;
        }

        var wordChar = IsWordChar(_elements[i].Char);
        while (i < _elements.Count && !_elements[i].IsToken &&
               !IsWhitespaceElement(_elements[i]) &&
               IsWordChar(_elements[i].Char) == wordChar)
        {
            i++;
        }

        CursorIndex = i;
        return true;
    }

    /// <summary>Moves to the start of the current logical line (or start of buffer).</summary>
    public bool MoveHome()
    {
        var lineStart = FindLineStart(CursorIndex);
        if (CursorIndex == lineStart)
            return false;
        CursorIndex = lineStart;
        return true;
    }

    /// <summary>Moves to the end of the current logical line (or end of buffer).</summary>
    public bool MoveEnd()
    {
        var lineEnd = FindLineEnd(CursorIndex);
        if (CursorIndex == lineEnd)
            return false;
        CursorIndex = lineEnd;
        return true;
    }

    /// <summary>
    /// Moves to the previous logical line when editing multiline input. Returns <c>false</c> when
    /// already on the first line so the caller can navigate prompt history.
    /// </summary>
    public bool MoveUp()
    {
        var lineStart = FindLineStart(CursorIndex);
        if (lineStart == 0)
            return false;

        var col = CursorIndex - lineStart;
        var prevLineEnd = lineStart - 1; // index of the '\n'
        var prevLineStart = FindLineStart(prevLineEnd);
        var prevLineLength = prevLineEnd - prevLineStart;
        CursorIndex = prevLineStart + Math.Min(col, prevLineLength);
        return true;
    }

    /// <summary>
    /// Moves to the next logical line when editing multiline input. Returns <c>false</c> when
    /// already on the last line so the caller can navigate prompt history.
    /// </summary>
    public bool MoveDown()
    {
        var lineStart = FindLineStart(CursorIndex);
        var lineEnd = FindLineEnd(CursorIndex);
        if (lineEnd >= _elements.Count)
            return false;

        var col = CursorIndex - lineStart;
        var nextLineStart = lineEnd + 1;
        var nextLineEnd = FindLineEnd(nextLineStart);
        var nextLineLength = nextLineEnd - nextLineStart;
        CursorIndex = nextLineStart + Math.Min(col, nextLineLength);
        return true;
    }

    public bool Backspace()
    {
        if (CursorIndex <= 0)
            return false;
        CursorIndex--;
        _elements.RemoveAt(CursorIndex);
        return true;
    }

    public bool Delete()
    {
        if (CursorIndex >= _elements.Count)
            return false;
        _elements.RemoveAt(CursorIndex);
        return true;
    }

    public bool DeleteWordBackward()
    {
        if (CursorIndex <= 0)
            return false;
        var end = CursorIndex;
        MoveWordLeft();
        var count = end - CursorIndex;
        if (count <= 0)
            return false;
        _elements.RemoveRange(CursorIndex, count);
        return true;
    }

    public bool DeleteWordForward()
    {
        if (CursorIndex >= _elements.Count)
            return false;
        var start = CursorIndex;
        MoveWordRight();
        var count = CursorIndex - start;
        if (count <= 0)
            return false;
        _elements.RemoveRange(start, count);
        CursorIndex = start;
        return true;
    }

    public bool DeleteToLineStart()
    {
        if (CursorIndex <= 0)
            return false;
        var lineStart = FindLineStart(CursorIndex);
        if (lineStart == CursorIndex)
        {
            // At start of a continuation line: delete the preceding newline.
            CursorIndex--;
            _elements.RemoveAt(CursorIndex);
            return true;
        }
        var count = CursorIndex - lineStart;
        _elements.RemoveRange(lineStart, count);
        CursorIndex = lineStart;
        return true;
    }

    public bool DeleteToLineEnd()
    {
        if (CursorIndex >= _elements.Count)
            return false;
        var lineEnd = FindLineEnd(CursorIndex);
        if (lineEnd == CursorIndex)
        {
            // At end of a logical line: delete the newline itself.
            _elements.RemoveAt(CursorIndex);
            return true;
        }
        _elements.RemoveRange(CursorIndex, lineEnd - CursorIndex);
        return true;
    }

    internal static bool ShouldCollapse(string normalized) =>
        normalized.Contains('\n', StringComparison.Ordinal) ||
        normalized.Length > InlineLengthThreshold;

    internal static string FormatPasteLabel(int id, string normalized)
    {
        var extraLines = CountNewlines(normalized);
        if (extraLines > 0)
        {
            var unit = extraLines == 1 ? "line" : "lines";
            return $"[Pasted text #{id} +{extraLines} {unit}]";
        }
        return $"[Pasted text #{id} ({normalized.Length} chars)]";
    }

    internal static string FormatEditorLabel(string normalized)
    {
        var extraLines = CountNewlines(normalized);
        if (extraLines > 0)
        {
            var unit = extraLines == 1 ? "line" : "lines";
            return $"[Edited text +{extraLines} {unit}]";
        }
        return $"[Edited text ({normalized.Length} chars)]";
    }

    private static int CountNewlines(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
                count++;
        }
        return count;
    }

    private int FindLineStart(int index)
    {
        var i = Math.Min(index, _elements.Count);
        while (i > 0)
        {
            var el = _elements[i - 1];
            if (!el.IsToken && el.Char == '\n')
                break;
            i--;
        }
        return i;
    }

    private int FindLineEnd(int index)
    {
        var i = Math.Max(0, index);
        while (i < _elements.Count)
        {
            var el = _elements[i];
            if (!el.IsToken && el.Char == '\n')
                break;
            i++;
        }
        return i;
    }

    private static bool IsWhitespaceElement(Element el) =>
        !el.IsToken && char.IsWhiteSpace(el.Char);

    private static bool IsWordChar(char ch) =>
        char.IsLetterOrDigit(ch) || ch == '_';
}
