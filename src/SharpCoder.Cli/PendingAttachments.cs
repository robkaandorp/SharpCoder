using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SharpCoder.Cli;

/// <summary>
/// Thread-safe holder for attachments staged via <c>/attach</c> (or startup <c>chat --attach</c>)
/// awaiting submission with the next user prompt.
/// </summary>
internal sealed class PendingAttachments
{
    private readonly object _gate = new();
    private readonly List<(long Id, StagedAttachment Item)> _items = [];
    private long _nextId = 1;
    private volatile int _count;

    /// <summary>Current staged attachment count (lock-free read safe for status-bar heartbeats).</summary>
    public int Count => _count;

    /// <summary>Returns a point-in-time snapshot of the staged attachments.</summary>
    public IReadOnlyList<StagedAttachment> Snapshot()
    {
        lock (_gate)
        {
            if (_items.Count == 0)
                return [];
            var result = new StagedAttachment[_items.Count];
            for (var i = 0; i < _items.Count; i++)
                result[i] = _items[i].Item;
            return result;
        }
    }

    /// <summary>Appends one staged attachment.</summary>
    public void Add(StagedAttachment item) => AddTracked(item);

    /// <summary>Appends one staged attachment and returns its unique staging ID.</summary>
    public long AddTracked(StagedAttachment item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_gate)
        {
            var id = _nextId++;
            _items.Add((id, item));
            _count = _items.Count;
            return id;
        }
    }

    /// <summary>Appends multiple staged attachments atomically.</summary>
    public void AddRange(IEnumerable<StagedAttachment> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        lock (_gate)
        {
            foreach (var item in items)
                _items.Add((_nextId++, item));
            _count = _items.Count;
        }
    }

    /// <summary>Appends multiple staged attachments atomically and returns their assigned staging IDs.</summary>
    public IReadOnlyList<long> AddRangeTracked(IReadOnlyList<StagedAttachment> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
            return [];

        var ids = new long[items.Count];
        lock (_gate)
        {
            for (var i = 0; i < items.Count; i++)
            {
                var id = _nextId++;
                _items.Add((id, items[i]));
                ids[i] = id;
            }
            _count = _items.Count;
        }
        return ids;
    }

    /// <summary>Removes one staged attachment by its unique staging ID.</summary>
    public bool TryRemoveById(long stagingId, out StagedAttachment? removed)
    {
        removed = null;
        if (stagingId <= 0)
            return false;

        lock (_gate)
        {
            for (var i = 0; i < _items.Count; i++)
            {
                if (_items[i].Id == stagingId)
                {
                    removed = _items[i].Item;
                    _items.RemoveAt(i);
                    _count = _items.Count;
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>Removes one staged attachment by 1-based index or case-insensitive display/file name.</summary>
    public bool TryRemove(string indexOrName, out StagedAttachment? removed)
    {
        removed = null;
        var selector = indexOrName.Trim();
        if (selector.Length == 0)
            return false;

        lock (_gate)
        {
            if (int.TryParse(selector, out var oneBased) && oneBased >= 1 && oneBased <= _items.Count)
            {
                removed = _items[oneBased - 1].Item;
                _items.RemoveAt(oneBased - 1);
                _count = _items.Count;
                return true;
            }

            for (var i = 0; i < _items.Count; i++)
            {
                var item = _items[i].Item;
                if (string.Equals(item.DisplayName, selector, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(item.SourcePath), selector, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.SourcePath, selector, StringComparison.OrdinalIgnoreCase))
                {
                    removed = item;
                    _items.RemoveAt(i);
                    _count = _items.Count;
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Removes all staged attachments and returns how many were cleared.</summary>
    public int Clear()
    {
        lock (_gate)
        {
            var count = _items.Count;
            _items.Clear();
            _count = 0;
            return count;
        }
    }

    /// <summary>Formats a concise badge label such as <c>1 attachment</c> or <c>2 attachments</c>.</summary>
    public static string FormatCountLabel(int count) =>
        count == 1 ? "1 attachment" : $"{count} attachments";
}
