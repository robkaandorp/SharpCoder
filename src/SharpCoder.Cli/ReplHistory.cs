using System;
using System.Collections.Generic;
using Microsoft.Extensions.AI;

namespace SharpCoder.Cli;

/// <summary>
/// Bounded in-memory prompt history for an interactive REPL session. Preserves the current unsent
/// draft while navigating Up/Down through earlier prompts.
/// </summary>
internal sealed class ReplHistory
{
    private const int DefaultMaxEntries = 200;

    private readonly List<string> _entries = [];
    private readonly int _maxEntries;
    private int _cursor = -1;
    private string _savedDraft = string.Empty;

    public ReplHistory(int maxEntries = DefaultMaxEntries)
    {
        _maxEntries = Math.Max(1, maxEntries);
    }

    public int Count => _entries.Count;

    /// <summary>Appends a non-blank submitted prompt, deduplicating consecutive identical entries.</summary>
    public void Record(string? text)
    {
        ResetNavigation();
        if (string.IsNullOrWhiteSpace(text))
            return;

        if (_entries.Count > 0 && string.Equals(_entries[^1], text, StringComparison.Ordinal))
            return;

        _entries.Add(text);
        if (_entries.Count > _maxEntries)
            _entries.RemoveAt(0);
    }

    /// <summary>Moves to the previous (older) history entry, saving the current draft on first step.</summary>
    public bool TryMovePrevious(string currentDraft, out string value)
    {
        if (_entries.Count == 0)
        {
            value = string.Empty;
            return false;
        }

        if (_cursor == -1)
        {
            _savedDraft = currentDraft;
            _cursor = _entries.Count - 1;
            value = _entries[_cursor];
            return true;
        }

        if (_cursor == 0)
        {
            value = string.Empty;
            return false;
        }

        _cursor--;
        value = _entries[_cursor];
        return true;
    }

    /// <summary>Moves to the next (newer) history entry, restoring the saved draft at the bottom.</summary>
    public bool TryMoveNext(out string value)
    {
        if (_cursor == -1)
        {
            value = string.Empty;
            return false;
        }

        if (_cursor < _entries.Count - 1)
        {
            _cursor++;
            value = _entries[_cursor];
            return true;
        }

        _cursor = -1;
        value = _savedDraft;
        _savedDraft = string.Empty;
        return true;
    }

    /// <summary>Clears any active history-browsing position when the user edits or submits.</summary>
    public void ResetNavigation()
    {
        _cursor = -1;
        _savedDraft = string.Empty;
    }

    /// <summary>Replaces the recorded prompt history with user turns from <paramref name="session"/>.</summary>
    public void SeedFromSession(AgentSession? session)
    {
        _entries.Clear();
        ResetNavigation();
        if (session is null || session.MessageHistory.Count == 0)
            return;

        foreach (var message in session.MessageHistory)
        {
            if (message is null || message.Role != ChatRole.User ||
                ToolAttachmentInjection.IsSyntheticAttachmentMessage(message))
                continue;

            var text = message.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(text))
                Record(text);
        }
    }
}
