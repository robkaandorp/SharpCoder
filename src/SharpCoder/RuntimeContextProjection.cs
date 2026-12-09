using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace SharpCoder;

/// <summary>
/// Projects canonical messages into shallow outbound wire copies with frozen runtime footers
/// appended, without mutating <see cref="AgentSession.MessageHistory"/> or any input objects.
/// </summary>
internal static class RuntimeContextProjection
{
    /// <summary>
    /// Projects <paramref name="messages"/> onto wire-safe copies when any message carries
    /// <see cref="RuntimeContextMetadata.FooterKey"/>. Zero allocations beyond list materialization
    /// (and literally zero when <paramref name="messages"/> is already a list with no footers).
    /// </summary>
    public static IEnumerable<ChatMessage> ProjectMessages(IEnumerable<ChatMessage> messages)
    {
        if (messages is IReadOnlyList<ChatMessage> list)
            return ProjectReadOnlyList(list);

        var materialized = new List<ChatMessage>();
        foreach (var msg in messages)
            materialized.Add(msg);

        return ProjectReadOnlyList(materialized);
    }

    private static IReadOnlyList<ChatMessage> ProjectReadOnlyList(IReadOnlyList<ChatMessage> list)
    {
        List<ChatMessage>? rewritten = null;

        for (var i = 0; i < list.Count; i++)
        {
            var msg = list[i];
            var projected = ProjectMessage(msg);
            if (!ReferenceEquals(projected, msg))
            {
                if (rewritten is null)
                {
                    rewritten = new List<ChatMessage>(list.Count);
                    for (var j = 0; j < i; j++)
                        rewritten.Add(list[j]);
                }
                rewritten.Add(projected);
            }
            else if (rewritten is not null)
            {
                rewritten.Add(msg);
            }
        }

        return rewritten ?? list;
    }

    private static ChatMessage ProjectMessage(ChatMessage message)
    {
        if (message is null)
            return null!;

        if (message.Role == ChatRole.User)
            return ProjectUserMessage(message);

        if (message.Role == ChatRole.Tool)
            return ProjectToolMessage(message);

        // System & Assistant messages are passed through as exact same references.
        return message;
    }

    private static ChatMessage ProjectUserMessage(ChatMessage message)
    {
        if (!RuntimeContextMetadata.TryReadRuntimeContext(message.AdditionalProperties, out var tag))
            return message;

        var originalContents = message.Contents;
        var newContents = new List<AIContent>(originalContents.Count + 1);
        var lastTextIndex = -1;
        for (var i = originalContents.Count - 1; i >= 0; i--)
        {
            if (originalContents[i] is TextContent)
            {
                lastTextIndex = i;
                break;
            }
        }

        for (var i = 0; i < originalContents.Count; i++)
        {
            var item = originalContents[i];
            if (i == lastTextIndex && item is TextContent existingText)
            {
                var projectedText = string.IsNullOrEmpty(existingText.Text)
                    ? tag
                    : existingText.Text + "\n\n" + tag;
                newContents.Add(new TextContent(projectedText)
                {
                    Annotations = existingText.Annotations,
                    AdditionalProperties = RuntimeContextMetadata.CopyUnreservedAdditionalProperties(
                        existingText.AdditionalProperties)
                });
            }
            else
            {
                newContents.Add(item);
            }
        }

        if (lastTextIndex < 0)
            newContents.Add(new TextContent(tag));

        return new ChatMessage(message.Role, newContents)
        {
            AuthorName = message.AuthorName,
            MessageId = message.MessageId,
            CreatedAt = message.CreatedAt,
            AdditionalProperties = RuntimeContextMetadata.CopyUnreservedAdditionalProperties(
                message.AdditionalProperties)
        };
    }

    private static ChatMessage ProjectToolMessage(ChatMessage message)
    {
        var originalContents = message.Contents;
        List<AIContent>? newContents = null;

        for (var i = 0; i < originalContents.Count; i++)
        {
            var item = originalContents[i];
            if (item is FunctionResultContent frc
                && RuntimeContextMetadata.TryReadRuntimeContext(frc.AdditionalProperties, out var tag)
                && TryExtractProjectableString(frc.Result, out var text))
            {
                if (newContents is null)
                {
                    newContents = new List<AIContent>(originalContents.Count);
                    for (var j = 0; j < i; j++)
                        newContents.Add(originalContents[j]);
                }

                var projectedResult = string.IsNullOrEmpty(text) ? tag : text + "\n" + tag;
                newContents.Add(new FunctionResultContent(frc.CallId, projectedResult)
                {
                    Exception = frc.Exception,
                    Annotations = frc.Annotations,
                    AdditionalProperties = RuntimeContextMetadata.CopyUnreservedAdditionalProperties(
                        frc.AdditionalProperties)
                });
            }
            else if (item is FunctionResultContent unprojectedFrc
                && RuntimeContextMetadata.HasReservedKey(unprojectedFrc.AdditionalProperties))
            {
                // Scrub internal SharpCoder runtime metadata keys from unprojected structured
                // tool results so they never leak to custom IChatClient implementations.
                if (newContents is null)
                {
                    newContents = new List<AIContent>(originalContents.Count);
                    for (var j = 0; j < i; j++)
                        newContents.Add(originalContents[j]);
                }

                newContents.Add(new FunctionResultContent(unprojectedFrc.CallId, unprojectedFrc.Result)
                {
                    Exception = unprojectedFrc.Exception,
                    Annotations = unprojectedFrc.Annotations,
                    AdditionalProperties = RuntimeContextMetadata.CopyUnreservedAdditionalProperties(
                        unprojectedFrc.AdditionalProperties)
                });
            }
            else if (newContents is not null)
            {
                newContents.Add(item);
            }
        }

        if (newContents is null)
            return message;

        return new ChatMessage(message.Role, newContents)
        {
            AuthorName = message.AuthorName,
            MessageId = message.MessageId,
            CreatedAt = message.CreatedAt,
            AdditionalProperties = RuntimeContextMetadata.CopyUnreservedAdditionalProperties(
                message.AdditionalProperties)
        };
    }

    internal static bool TryExtractProjectableString(object? result, out string text)
    {
        switch (result)
        {
            case string s:
                text = s;
                return true;
            case JsonElement je when je.ValueKind == JsonValueKind.String:
                text = je.GetString() ?? string.Empty;
                return true;
            case null:
                text = string.Empty;
                return true;
            case JsonElement je when je.ValueKind == JsonValueKind.Null:
                text = string.Empty;
                return true;
            default:
                text = string.Empty;
                return false;
        }
    }
}

/// <summary>
/// Outbound delegating client that projects frozen runtime footers onto shallow wire copies
/// above <see cref="UsageRecordingChatClient"/> so usage attribution and providers see the exact
/// projected messages while canonical history stays unmodified.
/// </summary>
internal sealed class RuntimeContextProjectingChatClient : DelegatingChatClient
{
    public RuntimeContextProjectingChatClient(IChatClient innerClient) : base(innerClient) { }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => InnerClient.GetResponseAsync(
            RuntimeContextProjection.ProjectMessages(messages),
            options,
            cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => InnerClient.GetStreamingResponseAsync(
            RuntimeContextProjection.ProjectMessages(messages),
            options,
            cancellationToken);
}
