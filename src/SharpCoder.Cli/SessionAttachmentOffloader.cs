using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;
using SharpCoder.Providers;

namespace SharpCoder.Cli;

/// <summary>One image/PDF attachment evaluated during a model capability downgrade offload pass.</summary>
internal sealed record OffloadedAttachmentItem(
    string MediaType,
    string? DisplayName,
    string? SavedRelativePath,
    long Bytes,
    bool FailedToSave);

/// <summary>Summary of a session attachment offload pass.</summary>
internal sealed record AttachmentOffloadResult(
    int SavedCount,
    int FailedCount,
    IReadOnlyList<OffloadedAttachmentItem> Items,
    bool Ephemeral,
    bool UnknownImagesRetained = false)
{
    /// <summary>Number of attachments actually removed/moved out of session context.</summary>
    public int Count => SavedCount;

    public bool HasFailures => FailedCount > 0;

    public static AttachmentOffloadResult Empty { get; } = new(0, 0, Array.Empty<OffloadedAttachmentItem>(), false);
}

/// <summary>
/// Evaluates inline image/PDF <see cref="DataContent"/> items in <see cref="AgentSession.MessageHistory"/>
/// against an active model's <see cref="ProviderModelInfo"/> capabilities. Incompatible attachments
/// are persisted to <c>&lt;session&gt;/artifacts/attachments/</c> under a pinned origin write lease
/// and atomically replaced inline with deterministic text stubs. On a managed-session write failure,
/// the original inline attachment is preserved rather than destroyed. Offloaded attachments stay as
/// stubs if the user later switches back to a more capable model.
/// </summary>
internal static class SessionAttachmentOffloader
{
    /// <summary>Fast check to skip catalog lookups when the session has no inline image/PDF content.</summary>
    public static bool HasAnyImageOrPdf(AgentSession? session)
    {
        if (session is null || session.MessageHistory.Count == 0)
            return false;

        foreach (var msg in session.MessageHistory)
        {
            if (msg?.Contents is null)
                continue;
            foreach (var content in msg.Contents)
            {
                if (content is DataContent dc && IsImageOrPdf(dc.MediaType))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Shared media capability check using canonical base MIME types (parameters such as
    /// <c>;version=1.7</c> stripped):
    /// <list type="bullet">
    /// <item><c>application/pdf</c>, <c>image/heic</c>, <c>image/heif</c> always fail closed unless explicitly advertised.</item>
    /// <item>Standard <c>image/*</c> fails when the catalog proves no vision support or excludes the MIME type, and stays allowed when unknown/unavailable.</item>
    /// </list>
    /// </summary>
    public static bool IsMediaAllowedForModel(ProviderModelInfo? modelInfo, string? mediaType)
    {
        var normalized = ImageAttachmentValidation.NormalizeBaseMediaType(mediaType);
        if (normalized.Length == 0)
            return false;

        if (modelInfo is not null)
            return modelInfo.EvaluateMediaSupport(normalized) != MediaSupportLevel.Unsupported;

        // Catalog unavailable/offline: fail closed on PDF and HEIC/HEIF; allow standard images.
        return normalized is not ("application/pdf" or "image/heic" or "image/heif")
            && normalized.StartsWith("image/", StringComparison.Ordinal);
    }

    /// <summary>
    /// Offloads every <see cref="DataContent"/> image/PDF in <paramref name="agentSession"/> that
    /// <paramref name="targetModelInfo"/> does not support, staging all replacements without
    /// mutating live history until persistence succeeds. For managed sessions, requires an explicit
    /// matching <paramref name="origin"/> and holds its write lease across blob saves,
    /// <c>latest.json</c> write, and event logging.
    /// </summary>
    public static async Task<AttachmentOffloadResult> OffloadIncompatibleAsync(
        SessionManager sessions,
        AgentSession agentSession,
        string? targetModelDisplay,
        ProviderModelInfo? targetModelInfo,
        CancellationToken ct = default,
        ManagedSession? origin = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(agentSession);

        if (!HasAnyImageOrPdf(agentSession))
            return AttachmentOffloadResult.Empty;

        var safeModel = SanitizeSingleLine(targetModelDisplay, 120);
        if (safeModel.Length == 0)
            safeModel = "active model";

        var isManaged = sessions.HistoryEnabled;
        ManagedSession? boundOrigin = null;
        if (isManaged)
        {
            boundOrigin = origin ?? sessions.Active;
            if (boundOrigin is null ||
                boundOrigin.ArtifactsDirectory is null ||
                !string.Equals(boundOrigin.Session.SessionId, agentSession.SessionId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Cannot offload attachments because the managed session origin does not match the target AgentSession.");
            }
        }

        // Hold the origin write lease across blob saves, latest.json persistence, and event append
        // so a concurrent rename/switch cannot move the directory mid-transaction.
        using var lease = boundOrigin is not null ? SessionManager.EnterOriginArtifactWrite(boundOrigin) : null;

        var stagedReplacements = new List<(int MessageIndex, ChatMessage Message)>();
        var items = new List<OffloadedAttachmentItem>();
        var savedCount = 0;
        var failedCount = 0;
        var unknownImagesRetained = false;

        for (var m = 0; m < agentSession.MessageHistory.Count; m++)
        {
            ct.ThrowIfCancellationRequested();
            var msg = agentSession.MessageHistory[m];
            if (msg?.Contents is null || msg.Contents.Count == 0)
                continue;

            List<AIContent>? rebuilt = null;
            for (var i = 0; i < msg.Contents.Count; i++)
            {
                if (msg.Contents[i] is not DataContent dc || !IsImageOrPdf(dc.MediaType))
                    continue;

                var mediaType = ImageAttachmentValidation.NormalizeBaseMediaType(dc.MediaType);
                if (IsMediaAllowedForModel(targetModelInfo, mediaType))
                {
                    if (targetModelInfo is null ||
                        targetModelInfo.EvaluateMediaSupport(mediaType) == MediaSupportLevel.Unknown)
                    {
                        unknownImagesRetained = true;
                    }
                    continue;
                }

                var displayName = ImageAttachmentValidation.SanitizeDisplayName(dc.Name);
                var bytes = dc.Data.ToArray();

                if (isManaged && boundOrigin is not null)
                {
                    string? savedPath = null;
                    try
                    {
                        var stored = await SessionAttachmentStore.SaveAsync(
                            boundOrigin,
                            sessions.HomePath,
                            bytes,
                            mediaType,
                            displayName,
                            ct).ConfigureAwait(false);
                        savedPath = stored.RelativePath;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Preserve the original inline DataContent when disk offload fails rather
                        // than permanently destroying managed user data!
                        failedCount++;
                        items.Add(new OffloadedAttachmentItem(mediaType, displayName, null, bytes.Length, FailedToSave: true));
                        continue;
                    }

                    var stubText = BuildManagedStubText(mediaType, displayName, savedPath, safeModel);
                    rebuilt ??= new List<AIContent>(msg.Contents);
                    rebuilt[i] = new TextContent(stubText);
                    savedCount++;
                    items.Add(new OffloadedAttachmentItem(mediaType, displayName, savedPath, bytes.Length, FailedToSave: false));
                }
                else
                {
                    // Explicit --no-session-history ephemeral mode: stage removal in memory only.
                    var stubText = BuildEphemeralStubText(mediaType, displayName, safeModel);
                    rebuilt ??= new List<AIContent>(msg.Contents);
                    rebuilt[i] = new TextContent(stubText);
                    savedCount++;
                    items.Add(new OffloadedAttachmentItem(mediaType, displayName, null, bytes.Length, FailedToSave: false));
                }
            }

            if (rebuilt is not null)
            {
                stagedReplacements.Add((m, new ChatMessage(msg.Role, rebuilt)
                {
                    AuthorName = msg.AuthorName,
                    MessageId = msg.MessageId,
                    CreatedAt = msg.CreatedAt,
                    AdditionalProperties = msg.AdditionalProperties is null
                        ? null
                        : new AdditionalPropertiesDictionary(msg.AdditionalProperties),
                }));
            }
        }

        ct.ThrowIfCancellationRequested();

        if (savedCount == 0)
        {
            return new AttachmentOffloadResult(
                SavedCount: 0,
                FailedCount: failedCount,
                Items: items,
                Ephemeral: !isManaged,
                UnknownImagesRetained: unknownImagesRetained);
        }

        // For managed sessions, build a staged transcript snapshot and persist latest.json BEFORE
        // mutating live in-memory history so an I/O failure on latest.json leaves live history intact.
        if (isManaged && boundOrigin is not null)
        {
            var stagedSession = new AgentSession
            {
                SessionId = agentSession.SessionId,
                MessageHistory = new List<ChatMessage>(agentSession.MessageHistory),
                TotalToolCalls = agentSession.TotalToolCalls,
                InputTokensUsed = agentSession.InputTokensUsed,
                OutputTokensUsed = agentSession.OutputTokensUsed,
                Usage = agentSession.Usage,
                LastKnownContextTokens = 0,
                CreatedAt = agentSession.CreatedAt,
                LastActivityAt = agentSession.LastActivityAt,
                LastTurnStartedAt = agentSession.LastTurnStartedAt,
            };
            foreach (var (idx, replacement) in stagedReplacements)
                stagedSession.MessageHistory[idx] = replacement;

            await sessions.SaveLatestForOriginAsync(boundOrigin, stagedSession, CancellationToken.None)
                .ConfigureAwait(false);
        }

        // Durable write succeeded (or ephemeral mode): commit staged replacements atomically in memory.
        foreach (var (idx, replacement) in stagedReplacements)
            agentSession.MessageHistory[idx] = replacement;
        agentSession.LastKnownContextTokens = 0;

        if (isManaged && boundOrigin is not null)
        {
            var distinctTypes = items
                .Where(i => !i.FailedToSave)
                .Select(i => i.MediaType)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            await sessions.RecordAttachmentsOffloadedAsync(
                boundOrigin,
                savedCount,
                failedCount,
                safeModel,
                distinctTypes,
                CancellationToken.None).ConfigureAwait(false);
        }

        return new AttachmentOffloadResult(
            SavedCount: savedCount,
            FailedCount: failedCount,
            Items: items,
            Ephemeral: !isManaged,
            UnknownImagesRetained: unknownImagesRetained);
    }

    /// <summary>Formats a concise single-line CLI notice summarizing offloaded and/or failed attachments.</summary>
    public static string FormatNotice(AttachmentOffloadResult result, string? targetModelDisplay)
    {
        var safeModel = SanitizeSingleLine(targetModelDisplay, 120);
        if (safeModel.Length == 0)
            safeModel = "active model";

        if (result.Ephemeral)
        {
            var noun = result.SavedCount == 1 ? "attachment" : "attachments";
            return $"Removed {result.SavedCount} unsupported {noun} from context for {safeModel} " +
                   "(session history is disabled, so files were not saved).";
        }

        var savedPaths = result.Items
            .Where(i => !i.FailedToSave && !string.IsNullOrWhiteSpace(i.SavedRelativePath))
            .Select(i => i.SavedRelativePath!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (result.SavedCount > 0)
        {
            var noun = result.SavedCount == 1 ? "attachment" : "attachments";
            var shown = savedPaths.Count <= 3
                ? string.Join(", ", savedPaths)
                : $"{string.Join(", ", savedPaths.Take(3))}, +{savedPaths.Count - 3} more";
            var failSuffix = result.FailedCount > 0
                ? $" ({result.FailedCount} failed to save and remained in context)"
                : string.Empty;
            return $"Moved {result.SavedCount} {noun} unsupported by {safeModel} out of context to {shown}{failSuffix}. " +
                   "Delegate to a vision sub-agent or re-attach after switching back if needed.";
        }

        if (result.FailedCount > 0)
        {
            var noun = result.FailedCount == 1 ? "attachment" : "attachments";
            return $"Failed to offload {result.FailedCount} {noun} unsupported by {safeModel} to artifacts/attachments/; " +
                   "kept original attachments intact in session history.";
        }

        return string.Empty;
    }

    /// <summary>Strips control, Unicode bidi/format, and line/paragraph separator characters for safe single-line display/logging.</summary>
    internal static string SanitizeSingleLine(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var sb = new StringBuilder(Math.Min(text.Length, maxLength));
        foreach (var ch in text)
        {
            if (char.IsControl(ch) ||
                char.GetUnicodeCategory(ch) is UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator)
            {
                continue;
            }

            sb.Append(ch);
            if (sb.Length >= maxLength)
                break;
        }

        return sb.ToString().Trim();
    }

    private static string BuildManagedStubText(
        string mediaType,
        string? displayName,
        string savedRelativePath,
        string safeModel)
    {
        var namePart = displayName is null ? string.Empty : $"'{displayName}' ";
        return $"[{mediaType} attachment {namePart}moved to '{savedRelativePath}' (unsupported by {safeModel})]";
    }

    private static string BuildEphemeralStubText(
        string mediaType,
        string? displayName,
        string safeModel)
    {
        var namePart = displayName is null ? string.Empty : $"'{displayName}' ";
        return $"[{mediaType} attachment {namePart}removed (unsupported by {safeModel}; session history disabled)]";
    }

    private static bool IsImageOrPdf(string? mediaType)
    {
        var normalized = ImageAttachmentValidation.NormalizeBaseMediaType(mediaType);
        return normalized.StartsWith("image/", StringComparison.Ordinal) || normalized == "application/pdf";
    }
}
