using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharpCoder.Providers;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// REPL slash command handler for <c>/attach</c>:
/// <list type="bullet">
/// <item><c>/attach</c> or <c>/attach list</c> — show currently staged attachments</item>
/// <item><c>/attach &lt;path&gt; [path...]</c> — validate and stage image/PDF files for the next turn</item>
/// <item><c>/attach remove &lt;index|name&gt;</c> — unstage one item</item>
/// <item><c>/attach clear</c> — unstage all pending items</item>
/// </list>
/// </summary>
internal sealed class AttachmentCommandHandler(
    ConsoleUi ui,
    PendingAttachments pending,
    string workDirectory,
    Func<CancellationToken, Task<(string? ModelDisplay, ProviderModelInfo? ModelInfo)>> resolveActiveModelAsync,
    Func<CancellationToken, Task<ClipboardImageResult>>? readClipboardImage = null,
    Func<bool>? canUseClipboard = null)
{
    private const int MaxReportedErrors = ImageAttachmentValidation.MaxAttachmentCount;

    private readonly ConsoleUi _ui = ui;
    private readonly PendingAttachments _pending = pending;
    private readonly string _workDirectory = workDirectory;
    private readonly Func<CancellationToken, Task<(string? ModelDisplay, ProviderModelInfo? ModelInfo)>> _resolveActiveModelAsync =
        resolveActiveModelAsync;
    private readonly Func<CancellationToken, Task<ClipboardImageResult>> _readClipboardImage =
        readClipboardImage ?? ClipboardImageReader.TryReadPngAsync;
    private readonly Func<bool> _canUseClipboard = canUseClipboard ?? (() => true);

    public async Task HandleAsync(string? arg, CancellationToken ct = default)
    {
        if (!AttachmentInputLoader.TrySplitCommandArguments(arg, out var tokens, out var splitError))
        {
            _ui.Error(splitError ?? "Invalid /attach arguments.");
            return;
        }

        if (tokens.Count == 0 ||
            (tokens.Count == 1 && string.Equals(tokens[0], "list", StringComparison.OrdinalIgnoreCase)))
        {
            ShowList();
            return;
        }

        if (string.Equals(tokens[0], "clipboard", StringComparison.OrdinalIgnoreCase))
        {
            if (tokens.Count > 1)
            {
                _ui.Error("/attach clipboard takes no arguments.");
                return;
            }
            if (!_canUseClipboard())
            {
                _ui.Error("/attach clipboard requires an interactive terminal (unavailable in redirected, plain, or --raw mode).");
                return;
            }
            await TryStageClipboardImageAsync(ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(tokens[0], "clear", StringComparison.OrdinalIgnoreCase))
        {
            if (tokens.Count > 1)
            {
                _ui.Error("/attach clear takes no arguments.");
                return;
            }
            var cleared = _pending.Clear();
            _ui.Info(cleared == 0
                ? "no staged attachments to clear."
                : $"cleared {PendingAttachments.FormatCountLabel(cleared)}.");
            return;
        }

        if (string.Equals(tokens[0], "remove", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(tokens[0], "rm", StringComparison.OrdinalIgnoreCase))
        {
            if (tokens.Count != 2)
            {
                _ui.Error("/attach remove requires an index or filename. Use /attach list to see staged items.");
                return;
            }
            if (!_pending.TryRemove(tokens[1], out var removed) || removed is null)
            {
                _ui.Error($"no staged attachment matching '{TerminalSanitizer.SanitizeSingleLine(tokens[1], 80)}'.");
                return;
            }
            _ui.Info($"removed attachment '{removed.DisplayName}'.");
            return;
        }

        // Snapshot current staging and resolve/deduplicate BEFORE opening or allocating bytes.
        var existing = _pending.Snapshot();
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seenResolved = new HashSet<string>(existing.Select(e => e.SourcePath), pathComparer);
        var remainingCount = ImageAttachmentValidation.MaxAttachmentCount - existing.Count;
        var remainingBytes = ImageAttachmentValidation.MaxTotalBytes - existing.Sum(e => e.SizeBytes);

        var loaded = new List<StagedAttachment>(Math.Min(tokens.Count, Math.Max(0, remainingCount)));
        var errors = new List<string>();
        foreach (var path in tokens)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path))
            {
                errors.Add("Attachment path must not be empty.");
                continue;
            }

            if (TerminalSanitizer.ContainsControlOrBidi(path))
            {
                errors.Add("Attachment path must not contain control or invisible formatting characters.");
                continue;
            }

            string resolvedPath;
            try
            {
                resolvedPath = AttachmentInputLoader.ResolveHumanPath(path, _workDirectory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                errors.Add($"Invalid attachment path '{TerminalSanitizer.SanitizeSingleLine(path, 160)}': {TerminalSanitizer.SanitizeSingleLine(ex.Message, 160)}");
                continue;
            }

            if (!seenResolved.Add(resolvedPath))
                continue;

            if (remainingCount <= 0)
            {
                errors.Add($"Too many attachments: maximum is {ImageAttachmentValidation.MaxAttachmentCount} per message.");
                break;
            }

            if (AttachmentInputLoader.TryLoadResolvedFile(
                    resolvedPath,
                    path,
                    remainingBytes,
                    allowSignatureOnly: false,
                    ct,
                    out var item,
                    out var error) &&
                item is not null)
            {
                loaded.Add(item);
                remainingCount--;
                remainingBytes -= item.SizeBytes;
            }
            else
            {
                errors.Add(error ?? $"Could not load '{TerminalSanitizer.SanitizeSingleLine(path, 120)}'.");
                if (remainingBytes <= 0)
                    break;
            }
        }

        if (errors.Count > 0)
        {
            foreach (var err in errors)
                _ui.Error(err);
            return;
        }

        if (loaded.Count == 0)
        {
            _ui.Info($"already staged — {PendingAttachments.FormatCountLabel(_pending.Count)} pending.");
            return;
        }

        await TryStagePathsCoreAsync(loaded, existing, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates and stages already-resolved media paths (used by drag-and-drop detection in
    /// <see cref="InteractiveReplReader"/>). Returns the assigned staging IDs and metadata for
    /// atomic prompt pills.
    /// </summary>
    public async Task<IReadOnlyList<(long StagingId, string DisplayName, bool IsPdf)>> TryStagePathsAsync(
        IReadOnlyList<string> resolvedPaths,
        CancellationToken ct = default)
    {
        if (resolvedPaths.Count == 0)
            return [];

        var existing = _pending.Snapshot();
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seenResolved = new HashSet<string>(existing.Select(e => e.SourcePath), pathComparer);
        var remainingCount = ImageAttachmentValidation.MaxAttachmentCount - existing.Count;
        var remainingBytes = ImageAttachmentValidation.MaxTotalBytes - existing.Sum(e => e.SizeBytes);

        var loaded = new List<StagedAttachment>(Math.Min(resolvedPaths.Count, Math.Max(0, remainingCount)));
        var errors = new List<string>();
        var loadAttempts = 0;
        foreach (var resolved in resolvedPaths)
        {
            ct.ThrowIfCancellationRequested();
            if (!seenResolved.Add(resolved))
                continue;

            if (remainingCount <= 0 || loadAttempts >= ImageAttachmentValidation.MaxAttachmentCount)
            {
                if (errors.Count < MaxReportedErrors)
                    errors.Add($"Too many attachments: maximum is {ImageAttachmentValidation.MaxAttachmentCount} per message.");
                break;
            }

            loadAttempts++;
            if (AttachmentInputLoader.TryLoadResolvedFile(
                    resolved,
                    Path.GetFileName(resolved),
                    remainingBytes,
                    allowSignatureOnly: false,
                    ct,
                    out var item,
                    out var error) &&
                item is not null)
            {
                loaded.Add(item);
                remainingCount--;
                remainingBytes -= item.SizeBytes;
            }
            else
            {
                if (errors.Count < MaxReportedErrors)
                    errors.Add(error ?? $"Could not load '{TerminalSanitizer.SanitizeSingleLine(Path.GetFileName(resolved), 120)}'.");
                if (remainingBytes <= 0 || errors.Count >= MaxReportedErrors)
                    break;
            }
        }

        if (errors.Count > 0)
        {
            foreach (var err in errors)
                _ui.Error(err);
            return [];
        }

        if (loaded.Count == 0)
        {
            _ui.Info($"already staged — {PendingAttachments.FormatCountLabel(_pending.Count)} pending.");
            return [];
        }

        return await TryStagePathsCoreAsync(loaded, existing, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Captures a PNG image from the OS clipboard, validates signature/limits/capabilities, and stages it.
    /// Returns the assigned staging ID and filename on success, or <see langword="null"/> otherwise.
    /// </summary>
    public async Task<(long StagingId, string DisplayName)?> TryStageClipboardImageAsync(CancellationToken ct = default)
    {
        var clip = await _readClipboardImage(ct).ConfigureAwait(false);
        if (!clip.Succeeded || clip.PngBytes is null || clip.PngBytes.Length == 0)
        {
            _ui.Warning(clip.ErrorMessage ?? "No image found on the clipboard.");
            return null;
        }

        if (clip.PngBytes.Length > ImageAttachmentValidation.MaxTotalBytes)
        {
            _ui.Error(
                $"Clipboard image ({AttachmentInputLoader.FormatBytes(clip.PngBytes.Length)}) exceeds the maximum allowed size of " +
                $"{AttachmentInputLoader.FormatBytes(ImageAttachmentValidation.MaxTotalBytes)}.");
            return null;
        }

        if (!ImageAttachmentValidation.HasValidSignature(clip.PngBytes, "image/png"))
        {
            _ui.Error("Clipboard data does not contain a valid PNG image signature.");
            return null;
        }

        var fileName = ImageAttachmentValidation.SanitizeDisplayName(clip.FileName) ?? ClipboardImageReader.GenerateFileName();
        var item = new StagedAttachment(
            new ImageAttachment
            {
                Data = clip.PngBytes,
                MediaType = "image/png",
                Name = fileName,
            },
            $"clipboard:{fileName}",
            clip.PngBytes.Length);

        var existing = _pending.Snapshot();
        var staged = await TryStagePathsCoreAsync([item], existing, ct).ConfigureAwait(false);
        if (staged.Count == 0)
            return null;

        return (staged[0].StagingId, staged[0].DisplayName);
    }

    /// <summary>Unstages one attachment when its atomic pill is deleted from the prompt buffer.</summary>
    public void UnstageById(long stagingId) => _pending.TryRemoveById(stagingId, out _);

    private async Task<IReadOnlyList<(long StagingId, string DisplayName, bool IsPdf)>> TryStagePathsCoreAsync(
        List<StagedAttachment> loaded,
        IReadOnlyList<StagedAttachment> existing,
        CancellationToken ct)
    {
        var (modelDisplay, modelInfo) = await _resolveActiveModelAsync(ct).ConfigureAwait(false);
        var combined = new List<StagedAttachment>(existing.Count + loaded.Count);
        combined.AddRange(existing);
        combined.AddRange(loaded);

        var compat = AttachmentInputLoader.EvaluateCompatibility(combined, modelInfo, modelDisplay);
        foreach (var warning in compat.Warnings)
            _ui.Warning(warning);

        if (!compat.IsAllowed)
        {
            foreach (var err in compat.Errors)
                _ui.Error(err);
            return [];
        }

        var ids = _pending.AddRangeTracked(loaded);
        var result = new (long StagingId, string DisplayName, bool IsPdf)[loaded.Count];
        for (var i = 0; i < loaded.Count; i++)
            result[i] = (ids[i], loaded[i].DisplayName, loaded[i].IsPdf);

        if (loaded.Count == 1)
        {
            var item = loaded[0];
            _ui.Info(
                $"staged '{item.DisplayName}' ({item.MediaType}, {AttachmentInputLoader.FormatBytes(item.SizeBytes)}) — " +
                $"{PendingAttachments.FormatCountLabel(_pending.Count)} pending.");
        }
        else
        {
            var names = string.Join(", ", loaded.Select(a => a.DisplayName));
            _ui.Info(
                $"staged {loaded.Count} attachments ({names}) — " +
                $"{PendingAttachments.FormatCountLabel(_pending.Count)} pending.");
        }

        return result;
    }

    /// <summary>
    /// Re-validates any staged attachments after a model switch or session open. Keeps them staged
    /// so the user can either remove them or switch back to a capable model.
    /// </summary>
    public void WarnIfIncompatible(string? modelDisplay, ProviderModelInfo? modelInfo)
    {
        var items = _pending.Snapshot();
        if (items.Count == 0)
            return;

        var compat = AttachmentInputLoader.EvaluateCompatibility(items, modelInfo, modelDisplay);
        if (compat.IsAllowed)
            return;

        var safeModel = TerminalSanitizer.SanitizeSingleLine(
            string.IsNullOrWhiteSpace(modelDisplay) ? "active model" : modelDisplay,
            120);
        var incompatibleNames = compat.Incompatible
            .Select(i => i.DisplayName)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var detail = incompatibleNames.Count > 0
            ? $" ({string.Join(", ", incompatibleNames)})"
            : string.Empty;
        _ui.Warning(
            $"Staged attachments{detail} are incompatible with '{safeModel}' and will block sending. " +
            "Use /attach remove <index|name>, /attach clear, or switch back to a compatible model.");
    }

    /// <summary>Clears staged attachments silently when switching sessions or clearing context.</summary>
    public void ClearForTransition() => _pending.Clear();

    private void ShowList()
    {
        var items = _pending.Snapshot();
        if (items.Count == 0)
        {
            _ui.Info("no attachments staged. Use /attach <path> [path...] or inline @path.");
            return;
        }

        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("[dim]#[/]")
            .AddColumn("[dim]Name[/]")
            .AddColumn("[dim]Type[/]")
            .AddColumn("[dim]Size[/]");

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            table.AddRow(
                (i + 1).ToString(CultureInfo.InvariantCulture),
                Markup.Escape(item.DisplayName),
                Markup.Escape(item.MediaType),
                Markup.Escape(AttachmentInputLoader.FormatBytes(item.SizeBytes)));
        }

        SpectreWidgets.WriteWidget(_ui.RenderConsole, table);
    }
}
