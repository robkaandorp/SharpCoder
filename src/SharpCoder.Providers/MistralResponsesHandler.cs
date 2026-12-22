using System.Buffers;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SharpCoder.Providers;

/// <summary>
/// Credential-free exception produced by the Mistral transport/adapter layer.
/// Never retains raw provider payloads or untrusted inner exception chains.
/// </summary>
internal sealed class MistralApiException : InvalidOperationException
{
    internal int? StatusCode { get; }
    internal bool IsTransientStreamError { get; }

    internal MistralApiException(string message, int? statusCode = null, bool isTransientStreamError = false)
        : base(message)
    {
        StatusCode = statusCode;
        IsTransientStreamError = isTransientStreamError;
    }
}

/// <summary>
/// Per-call observation shared between <see cref="MistralResponsesChatClient"/> and
/// <see cref="MistralResponsesHandler"/> via an <see cref="AsyncLocal{T}"/> scope so incomplete
/// terminal events surface an explicit <c>FinishReason</c> even when <c>OpenAI 2.15.0</c> leaves
/// <c>FinishReason</c> null.
/// </summary>
internal sealed class MistralResponseObservation
{
    internal static readonly AsyncLocal<MistralResponseObservation?> Current = new();

    internal string? IncompleteReason { get; set; }
    internal bool ReceivedHttp200Stream { get; set; }
}

/// <summary>
/// Metadata-only opt-in diagnostics handler placed <em>inside</em> Polly so each HTTP attempt records
/// safe request/status metadata under <c>SHARPCODER_DIAGNOSTICS_DIR</c> without reading bodies or
/// logging credentials, prompts, tool payloads, reasoning text, or raw error bodies.
/// </summary>
internal sealed class MistralDiagnosticsHandler : DelegatingHandler
{
    internal static readonly HttpRequestOptionsKey<string?> RequestModelKey =
        new("SharpCoder.Mistral.RequestModel");

    private static int _diagnosticsSeq;

    internal MistralDiagnosticsHandler(HttpMessageHandler innerHandler) : base(innerHandler)
    {
        ArgumentNullException.ThrowIfNull(innerHandler);
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var diagnosticsRoot = ChatClientFactory.ResolveDiagnosticsDirectory();
        if (diagnosticsRoot is null)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        var seq = Interlocked.Increment(ref _diagnosticsSeq);
        var sw = Stopwatch.StartNew();

        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            sw.Stop();
            WriteMetadataDiagnostic(
                diagnosticsRoot, seq, request, (int)response.StatusCode, sw.ElapsedMilliseconds, errorType: null);
            return response;
        }
        catch (Exception ex)
        {
            sw.Stop();
            WriteMetadataDiagnostic(
                diagnosticsRoot, seq, request, statusCode: null, sw.ElapsedMilliseconds, errorType: ex.GetType().Name);
            throw;
        }
    }

    private static void WriteMetadataDiagnostic(
        string root,
        int seq,
        HttpRequestMessage request,
        int? statusCode,
        long elapsedMs,
        string? errorType)
    {
        try
        {
            var dir = Path.Combine(root, "mistral-responses");
            Directory.CreateDirectory(dir);

            request.Options.TryGetValue(RequestModelKey, out var model);
            var payload = new JsonObject
            {
                ["seq"] = seq,
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
                ["method"] = request.Method.Method,
                ["host"] = request.RequestUri?.IdnHost,
                ["path"] = request.RequestUri?.AbsolutePath,
                ["model"] = model,
                ["status"] = statusCode,
                ["elapsed_ms"] = elapsedMs,
                ["error_type"] = errorType,
            };

            File.WriteAllText(
                Path.Combine(dir, $"{seq:D4}_meta.json"),
                payload.ToJsonString());
        }
        catch
        {
            // Diagnostics are strictly best-effort and must never break a request.
        }
    }
}

/// <summary>
/// Outer transport adapter for Mistral's <c>POST /v1/responses</c> endpoint.
/// Placed <em>outside</em> Polly's <c>ResilienceHandler</c> so that:
/// <list type="bullet">
///   <item><description>Outbound request validation and normalization run once before Polly sees the
///   request, producing a replayable <see cref="StringContent"/> with <c>"store": false</c>,
///   stateless enforcement (rejecting <c>previous_response_id</c>, <c>conversation</c>,
///   <c>background: true</c>, and non-POST continuation requests), and <c>reasoning.effort</c>
///   <c>"extra_high"</c>/<c>"xhigh"</c> → <c>"max"</c>.</description></item>
///   <item><description>Body-read or parsing failures after HTTP 200 never trigger Polly retries of
///   a billable POST request; the client adapter separately bounds transient SSE retries.</description></item>
///   <item><description>Final non-2xx responses are bounded and converted into credential-free
///   <see cref="MistralApiException"/>s before <c>OpenAI 2.15.0</c> can buffer open SSE error
///   streams or oversized payloads without cancellation.</description></item>
///   <item><description>2xx non-streaming JSON responses are size-bounded, validated for
///   <c>status: "failed"</c>/<c>"incomplete"</c>, timestamp-normalized, and reasoning-mirrored.</description></item>
///   <item><description>2xx SSE responses are wrapped in a complete-event normalizer that enforces
///   terminal events, rejects <c>response.failed</c>/<c>error</c>/premature EOF, and owns disposal
///   of the underlying <see cref="HttpContent"/>.</description></item>
/// </list>
/// </summary>
internal sealed class MistralResponsesHandler : DelegatingHandler
{
    private const string JsonMediaType = "application/json";
    private const string SseMediaType = "text/event-stream";
    private const string ResponsesPathSegment = "/responses";

    private const int MaxJsonResponseBytes = 32 * 1024 * 1024;
    private const int MaxErrorBodyBytes = 64 * 1024;
    private const int MaxSanitizedErrorChars = 512;
    private static readonly TimeSpan ErrorReadTimeout = TimeSpan.FromSeconds(5);

    private readonly string _apiKey;

    internal MistralResponsesHandler(HttpMessageHandler innerHandler, string apiKey = "") : base(innerHandler)
    {
        ArgumentNullException.ThrowIfNull(innerHandler);
        _apiKey = apiKey ?? string.Empty;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        var targetsResponses = path.EndsWith(ResponsesPathSegment, StringComparison.OrdinalIgnoreCase)
            || path.Contains(ResponsesPathSegment + "/", StringComparison.OrdinalIgnoreCase);

        if (targetsResponses && request.Method != HttpMethod.Post)
        {
            throw new InvalidOperationException(
                "Mistral's Responses API is stateless and does not support response retrieval or continuation.");
        }

        if (targetsResponses && request.Method == HttpMethod.Post &&
            request.Content is not null && IsJsonContent(request.Content))
        {
            await NormalizeRequestAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        // Final non-2xx error: handle OUTSIDE Polly and BEFORE OpenAI 2.15.0 calls BufferContent()
        // without cancellation (which hangs on open SSE error streams and buffers unbounded bodies).
        if (!response.IsSuccessStatusCode)
        {
            throw await BuildNonSuccessExceptionAsync(response, _apiKey, cancellationToken).ConfigureAwait(false);
        }

        if (response.Content is null)
            return response;

        try
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (IsJsonMediaType(mediaType))
            {
                await NormalizeJsonResponseAsync(response, _apiKey, cancellationToken).ConfigureAwait(false);
            }
            else if (string.Equals(mediaType, SseMediaType, StringComparison.OrdinalIgnoreCase))
            {
                await WrapSseResponseAsync(response, _apiKey, cancellationToken).ConfigureAwait(false);
            }

            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    // ------------------------------------------------------------------ outbound request normalization

    private static async Task NormalizeRequestAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var originalContent = request.Content!;
        var body = await originalContent.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (TryNormalizeRequestBody(body, out var rewritten, out var model))
        {
            request.Content = new StringContent(rewritten, Encoding.UTF8, JsonMediaType);
            originalContent.Dispose();
        }

        request.Options.Set(MistralDiagnosticsHandler.RequestModelKey, model);
    }

    internal static bool TryNormalizeRequestBody(string body, out string rewritten, out string? model)
    {
        rewritten = body;
        model = null;

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return false;
        }

        if (node is not JsonObject root)
            return false;

        if (root["model"] is JsonValue modelVal && modelVal.TryGetValue<string>(out var modelStr))
            model = ProviderModelCatalog.Sanitize(modelStr, 128);

        // Fail closed on stateful continuation options (e.g., via RawRepresentationFactory) rather
        // than silently stripping them and sending incomplete continuation-only input.
        var modified = false;

        if (root.TryGetPropertyValue("previous_response_id", out var prevIdNode))
        {
            if (prevIdNode is not null)
            {
                throw new InvalidOperationException(
                    "Mistral's Responses API is stateless and does not support previous_response_id.");
            }
            root.Remove("previous_response_id");
            modified = true;
        }

        if (root.TryGetPropertyValue("conversation", out var convNode))
        {
            if (convNode is not null)
            {
                throw new InvalidOperationException(
                    "Mistral's Responses API is stateless and does not support conversation state.");
            }
            root.Remove("conversation");
            modified = true;
        }

        if (root.TryGetPropertyValue("background", out var bgNode) && IsBooleanTrue(bgNode))
        {
            throw new InvalidOperationException(
                "Mistral's Responses API is stateless and does not support background responses.");
        }

        // Force store=false (prevents HTTP 400 code 3051 if caller/SDK ever sends store=true).
        if (!IsBooleanFalse(root["store"]))
        {
            root["store"] = false;
            modified = true;
        }

        // Rewrite reasoning.effort "extra_high" / "xhigh" -> "max" (Mistral rejects "xhigh").
        if (root["reasoning"] is JsonObject reasoningObj &&
            reasoningObj["effort"] is JsonValue effortVal &&
            effortVal.TryGetValue<string>(out var effortStr) &&
            (string.Equals(effortStr, "extra_high", StringComparison.Ordinal) ||
             string.Equals(effortStr, "xhigh", StringComparison.Ordinal)))
        {
            reasoningObj["effort"] = ChatClientFactory.MistralExtraHighMapping;
            modified = true;
        }

        if (!modified)
            return false;

        rewritten = root.ToJsonString();
        return true;
    }

    private static bool IsBooleanFalse(JsonNode? node)
    {
        if (node is JsonValue val)
        {
            if (val.TryGetValue<bool>(out var b))
                return !b;
            if (val.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.False)
                return true;
        }
        return false;
    }

    private static bool IsBooleanTrue(JsonNode? node)
    {
        if (node is JsonValue val)
        {
            if (val.TryGetValue<bool>(out var b))
                return b;
            if (val.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.True)
                return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ non-2xx bounded error mapping

    private static async Task<MistralApiException> BuildNonSuccessExceptionAsync(
        HttpResponseMessage response,
        string apiKey,
        CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        try
        {
            var mediaType = response.Content?.Headers.ContentType?.MediaType;
            // Never read an SSE or non-JSON error body: an open error stream would hang.
            if (response.Content is null || !IsJsonMediaType(mediaType))
                return new MistralApiException($"Mistral API error (HTTP {status}).", status);

            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(ErrorReadTimeout);

            string? jsonBody = null;
            try
            {
                jsonBody = await ReadBoundedStringAsync(
                    response.Content, MaxErrorBodyBytes, truncateOnLimit: true, readCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back to status-only error if reading the error body times out or fails.
            }

            if (string.IsNullOrWhiteSpace(jsonBody))
                return new MistralApiException($"Mistral API error (HTTP {status}).", status);

            return BuildStructuredApiException(jsonBody, status, apiKey);
        }
        finally
        {
            response.Dispose();
        }
    }

    internal static MistralApiException BuildStructuredApiException(string jsonBody, int? status, string apiKey)
    {
        string? errType = null;
        string? errCode = null;
        string? errMessage = null;

        try
        {
            using var doc = JsonDocument.Parse(jsonBody, new JsonDocumentOptions { MaxDepth = 16 });
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var source = doc.RootElement.TryGetProperty("error", out var errObj) && errObj.ValueKind == JsonValueKind.Object
                    ? errObj
                    : doc.RootElement;
                ExtractStructuredErrorFields(source, out errType, out errCode, out errMessage);
            }
        }
        catch (JsonException)
        {
            // Ignore malformed error body; emit status-only message below.
        }

        return FormatStructuredApiException(status, errType, errCode, errMessage, apiKey);
    }

    private static MistralApiException FormatStructuredApiException(
        int? status,
        string? rawType,
        string? rawCode,
        string? rawMessage,
        string apiKey,
        bool isFromSseStream = false)
    {
        var safeType = SanitizeAndRedact(rawType, apiKey, 64);
        var safeCode = SanitizeAndRedact(rawCode, apiKey, 64);
        var safeMsg = SanitizeAndRedact(rawMessage, apiKey, MaxSanitizedErrorChars);

        // Classify context overflow from structured metadata and the provider's human-readable
        // overflow messages. In particular, do not retry a failed response merely because its
        // message says "Prompt too long" without a machine-readable overflow tag.
        var isOverflow = IsContextOverflow(safeType, safeCode, safeMsg);

        var sb = new StringBuilder();
        sb.Append(status is { } s ? $"Mistral API error (HTTP {s})" : "Mistral API error");

        var tag = isOverflow && !string.Equals(safeType, "invalid_request_prompt_too_long", StringComparison.OrdinalIgnoreCase)
            ? "invalid_request_prompt_too_long"
            : !string.IsNullOrEmpty(safeType)
                ? safeType
                : safeCode;

        if (!string.IsNullOrEmpty(tag))
            sb.Append($" [{tag}]");
        if (!string.IsNullOrEmpty(safeMsg))
            sb.Append($": {safeMsg}");
        else
            sb.Append('.');

        var isTransient = isFromSseStream &&
                          IsTransientStreamError(safeType, safeCode, safeMsg);
        return new MistralApiException(sb.ToString(), status, isTransient);
    }

    /// <summary>
    /// Classifies an already sanitized SSE error. Unknown server/stream errors are retryable;
    /// deterministic request, authentication, permission, and lookup failures are not.
    /// </summary>
    internal static bool IsTransientStreamError(string? safeType, string? safeCode, string? safeMessage)
        => !IsContextOverflow(safeType, safeCode, safeMessage) &&
           !IsDeterministicClientError(safeType, safeCode);

    private static bool IsContextOverflow(string? safeType, string? safeCode, string? safeMessage)
        => string.Equals(safeType, "invalid_request_prompt_too_long", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(safeCode, "invalid_request_prompt_too_long", StringComparison.OrdinalIgnoreCase) ||
           safeMessage?.Contains("invalid_request_prompt_too_long", StringComparison.OrdinalIgnoreCase) == true ||
           safeMessage?.Contains("maximum context length", StringComparison.OrdinalIgnoreCase) == true ||
           safeMessage?.Contains("max prompt tokens", StringComparison.OrdinalIgnoreCase) == true ||
           safeMessage?.Contains("prompt too long", StringComparison.OrdinalIgnoreCase) == true ||
           safeMessage?.Contains("model_max_prompt_tokens_exceeded", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsDeterministicClientError(string? safeType, string? safeCode)
    {
        if (safeCode is "1500" or "3051" or "3059")
            return true;

        return StartsWithAny(safeType, "invalid_request", "authentication", "permission", "not_found",
                   "model_not_found", "bad_request", "context_length", "unauthorized", "invalid_api_key") ||
               StartsWithAny(safeCode, "invalid_request", "authentication", "permission", "not_found",
                   "model_not_found", "bad_request", "context_length", "unauthorized", "invalid_api_key");
    }

    private static bool StartsWithAny(string? value, params string[] prefixes)
        => value is not null && prefixes.Any(prefix => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static void ExtractStructuredErrorFields(
        JsonElement errObj,
        out string? errType,
        out string? errCode,
        out string? errMessage)
    {
        errType = TryReadJsonStringOrNumber(errObj, "type");
        errCode = TryReadJsonStringOrNumber(errObj, "code");
        errMessage = TryReadJsonStringOrNumber(errObj, "message");
    }

    private static void ExtractStructuredErrorFieldsFromNode(
        JsonObject? errObj,
        out string? errType,
        out string? errCode,
        out string? errMessage)
    {
        errType = TryReadNodeStringOrNumber(errObj, "type");
        errCode = TryReadNodeStringOrNumber(errObj, "code");
        errMessage = TryReadNodeStringOrNumber(errObj, "message");
    }

    private static string? TryReadJsonStringOrNumber(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el))
            return null;
        try
        {
            return el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Number => el.GetRawText(),
                _ => null,
            };
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string? TryReadNodeStringOrNumber(JsonObject? obj, string prop)
    {
        if (obj is null || !obj.TryGetPropertyValue(prop, out var node) || node is not JsonValue val)
            return null;
        if (val.TryGetValue<string>(out var s))
            return s;
        if (val.TryGetValue<long>(out var l))
            return l.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (val.TryGetValue<JsonElement>(out var el))
        {
            try
            {
                return el.ValueKind switch
                {
                    JsonValueKind.String => el.GetString(),
                    JsonValueKind.Number => el.GetRawText(),
                    _ => null,
                };
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
        return null;
    }

    internal static string SanitizeAndRedact(string? text, string apiKey, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var redacted = !string.IsNullOrEmpty(apiKey) && text.Contains(apiKey, StringComparison.Ordinal)
            ? text.Replace(apiKey, "[REDACTED]", StringComparison.Ordinal)
            : text;

        return ProviderModelCatalog.Sanitize(redacted, maxLength);
    }

    // ------------------------------------------------------------------ 2xx non-streaming JSON normalization

    private static async Task NormalizeJsonResponseAsync(HttpResponseMessage response, string apiKey, CancellationToken ct)
    {
        var originalContent = response.Content;
        if (originalContent.Headers.ContentLength is > MaxJsonResponseBytes)
            throw new MistralApiException("Mistral API response exceeded maximum allowed size.");

        var body = await ReadBoundedStringAsync(
            originalContent, MaxJsonResponseBytes, truncateOnLimit: false, ct).ConfigureAwait(false);

        if (!TryNormalizeNonStreamingResponseBody(body, apiKey, out var normalized))
            return;

        var replacement = new StringContent(normalized, Encoding.UTF8, JsonMediaType);
        CopyNonBodyHeaders(originalContent.Headers, replacement.Headers);
        response.Content = replacement;
        originalContent.Dispose();
    }

    internal static bool TryNormalizeNonStreamingResponseBody(string body, out string normalized)
        => TryNormalizeNonStreamingResponseBody(body, apiKey: string.Empty, out normalized);

    internal static bool TryNormalizeNonStreamingResponseBody(string body, string apiKey, out string normalized)
    {
        normalized = body;

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return false;
        }

        if (node is not JsonObject root)
            return false;

        // Enforce response status semantics: HTTP 200 with status="failed" must never succeed silently,
        // and status="incomplete" must never dispatch partial tool calls.
        var status = root["status"] is JsonValue sv && sv.TryGetValue<string>(out var st) ? st : null;
        if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
        {
            ExtractStructuredErrorFieldsFromNode(root["error"] as JsonObject, out var t, out var c, out var m);
            throw FormatStructuredApiException(null, t ?? "response_failed", c, m ?? "Mistral response ended with status 'failed'.", apiKey);
        }

        if (string.Equals(status, "incomplete", StringComparison.OrdinalIgnoreCase))
        {
            if (ContainsFunctionCall(root["output"] as JsonArray))
            {
                throw new MistralApiException("Mistral response ended with status 'incomplete' while emitting tool call(s).");
            }

            if (MistralResponseObservation.Current.Value is { } obs)
            {
                var reason = (root["incomplete_details"] as JsonObject)?["reason"] is JsonValue rv && rv.TryGetValue<string>(out var r)
                    ? r
                    : "incomplete";
                obs.IncompleteReason = reason;
            }
        }

        var modified = NormalizeTimestampProperties(root);
        if (root["response"] is JsonObject nestedResponse)
            modified |= NormalizeTimestampProperties(nestedResponse);

        modified |= MirrorReasoningTextIntoSummary(root);

        if (!modified)
            return false;

        normalized = root.ToJsonString();
        return true;
    }

    private static bool ContainsFunctionCall(JsonArray? output)
    {
        if (output is null)
            return false;
        foreach (var item in output)
        {
            if (item is JsonObject obj &&
                obj["type"] is JsonValue tv &&
                tv.TryGetValue<string>(out var itemType) &&
                string.Equals(itemType, "function_call", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<string> ReadBoundedStringAsync(
        HttpContent content,
        int maxBytes,
        bool truncateOnLimit,
        CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > maxBytes)
                {
                    if (truncateOnLimit)
                    {
                        var remaining = (int)(maxBytes - ms.Length);
                        if (remaining > 0)
                            ms.Write(buf, 0, remaining);
                        break;
                    }

                    throw new MistralApiException("Mistral API response exceeded maximum allowed size.");
                }

                ms.Write(buf, 0, read);
            }

            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static bool NormalizeTimestampProperties(JsonObject obj)
    {
        var modified = false;
        modified |= TruncateFloatPropertyToInt64(obj, "created_at");
        modified |= TruncateFloatPropertyToInt64(obj, "completed_at");
        return modified;
    }

    private static bool TruncateFloatPropertyToInt64(JsonObject obj, string propertyName)
    {
        if (!obj.TryGetPropertyValue(propertyName, out var node) || node is not JsonValue val)
            return false;

        if (val.TryGetValue<JsonElement>(out var el))
        {
            if (el.ValueKind != JsonValueKind.Number)
                return false;
            if (el.TryGetInt64(out _))
                return false;
            if (!el.TryGetDouble(out var dbl))
                return false;
            return TrySetTruncated(obj, propertyName, dbl);
        }

        if (val.TryGetValue<long>(out _) || val.TryGetValue<int>(out _))
            return false;

        if (val.TryGetValue<double>(out var d))
            return TrySetTruncated(obj, propertyName, d);

        if (val.TryGetValue<decimal>(out var dec))
        {
            var truncated = decimal.Truncate(dec);
            if (truncated < long.MinValue || truncated > long.MaxValue)
                return false;
            obj[propertyName] = (long)truncated;
            return true;
        }

        return false;
    }

    private static bool TrySetTruncated(JsonObject obj, string propertyName, double value)
    {
        if (!double.IsFinite(value))
            return false;

        var truncated = Math.Truncate(value);
        // (double)long.MaxValue rounds up to 2^63, so compare strictly below 9223372036854775808.0.
        if (truncated < -9223372036854775808.0 || truncated >= 9223372036854775808.0)
            return false;

        obj[propertyName] = (long)truncated;
        return true;
    }

    /// <summary>
    /// Mirrors non-streaming <c>output[].content</c> items of type <c>reasoning_text</c> into
    /// <c>output[].summary</c> as <c>summary_text</c> when <c>summary</c> is absent or empty.
    /// OpenAI 2.15.0 reads <c>summary[]</c> and otherwise emits an empty <c>TextReasoningContent</c>.
    /// </summary>
    private static bool MirrorReasoningTextIntoSummary(JsonObject root)
    {
        if (root["output"] is not JsonArray output)
            return false;

        var modified = false;
        foreach (var entry in output)
        {
            if (entry is not JsonObject item)
                continue;
            if (item["type"] is not JsonValue typeVal ||
                !typeVal.TryGetValue<string>(out var itemType) ||
                !string.Equals(itemType, "reasoning", StringComparison.Ordinal))
                continue;

            if (item["summary"] is JsonArray existingSummary && existingSummary.Count > 0)
                continue;

            if (item["content"] is not JsonArray content || content.Count == 0)
                continue;

            JsonArray? summary = null;
            foreach (var part in content)
            {
                if (part is not JsonObject partObj)
                    continue;
                if (partObj["type"] is not JsonValue ptVal ||
                    !ptVal.TryGetValue<string>(out var partType) ||
                    !string.Equals(partType, "reasoning_text", StringComparison.Ordinal))
                    continue;
                if (partObj["text"] is not JsonValue textVal ||
                    !textVal.TryGetValue<string>(out var text) ||
                    text.Length == 0)
                    continue;

                summary ??= [];
                summary.Add(new JsonObject
                {
                    ["type"] = "summary_text",
                    ["text"] = text,
                });
            }

            if (summary is not null)
            {
                item["summary"] = summary;
                modified = true;
            }
        }

        return modified;
    }

    // ------------------------------------------------------------------ 2xx streaming SSE wrapping

    private static async Task WrapSseResponseAsync(HttpResponseMessage response, string apiKey, CancellationToken ct)
    {
        var observation = MistralResponseObservation.Current.Value;
        if (observation is not null)
            observation.ReceivedHttp200Stream = true;

        var originalContent = response.Content;
        var innerStream = await originalContent.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var normalizingStream = new MistralSseTimestampNormalizingStream(
            innerStream, originalContent, apiKey, observation);

        var replacement = new StreamContent(normalizingStream);
        CopyNonBodyHeaders(originalContent.Headers, replacement.Headers);
        if (originalContent.Headers.ContentType is { } contentType)
            replacement.Headers.ContentType = contentType;
        response.Content = replacement;
    }

    private static void CopyNonBodyHeaders(HttpContentHeaders source, HttpContentHeaders target)
    {
        foreach (var header in source)
        {
            if (string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(header.Key, "Content-Encoding", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(header.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                continue;

            target.TryAddWithoutValidation(header.Key, header.Value);
        }
    }

    private static bool IsJsonContent(HttpContent content)
        => IsJsonMediaType(content.Headers.ContentType?.MediaType);

    private static bool IsJsonMediaType(string? mediaType)
        => string.Equals(mediaType, JsonMediaType, StringComparison.OrdinalIgnoreCase)
           || (mediaType is not null && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Incremental complete-event SSE stream that:
    /// <list type="bullet">
    ///   <item><description>Handles <c>\r\n</c>, <c>\n</c>, and bare <c>\r</c> line endings and
    ///   multi-line <c>data:</c> SSE events with arbitrary leading JSON whitespace.</description></item>
    ///   <item><description>Leaves ordinary single-line delta events untouched with zero JSON parsing.</description></item>
    ///   <item><description>Enforces a chunk-boundary-independent per-event byte cap.</description></item>
    ///   <item><description>Truncates float <c>created_at</c>/<c>completed_at</c> timestamps structurally.</description></item>
    ///   <item><description>Fails loudly with a sanitized <see cref="MistralApiException"/> on
    ///   <c>response.failed</c>, SSE <c>error</c>, <c>response.incomplete</c> with tool calls, or
    ///   premature EOF before a terminal event.</description></item>
    ///   <item><description>Owns disposal of both the inner stream and the original <see cref="HttpContent"/>.</description></item>
    /// </list>
    /// </summary>
    internal sealed class MistralSseTimestampNormalizingStream : Stream
    {
        private const int MaxEventBytes = 8 * 1024 * 1024;
        private static readonly byte[] CreatedAtBytes = "\"created_at\""u8.ToArray();
        private static readonly byte[] CompletedAtBytes = "\"completed_at\""u8.ToArray();
        private static readonly byte[] ResponseFailedBytes = "response.failed"u8.ToArray();
        private static readonly byte[] ResponseIncompleteBytes = "response.incomplete"u8.ToArray();
        private static readonly byte[] ResponseCompletedBytes = "response.completed"u8.ToArray();
        private static readonly byte[] FunctionCallBytes = "function_call"u8.ToArray();
        private static readonly byte[] ErrorEventBytes = "error"u8.ToArray();

        private readonly Stream _inner;
        private readonly IDisposable? _ownedContent;
        private readonly string _apiKey;
        private readonly MistralResponseObservation? _observation;
        private readonly byte[] _readBuffer = new byte[16 * 1024];
        private int _readOffset;
        private int _readLength;
        private bool _eof;

        private readonly ArrayBufferWriter<byte> _eventBuffer = new(2048);
        private bool _oversizedEvent;
        private bool _lastWasCr;
        private bool _lineHasContent;
        private int _dataLineCount;

        private bool _sawCompleted;
        private bool _sawIncomplete;
        private bool _sawToolCall;

        private readonly Queue<byte[]> _pendingChunks = new();
        private byte[]? _currentOutput;
        private int _currentOutputOffset;
        private bool _disposed;

        internal MistralSseTimestampNormalizingStream(
            Stream inner,
            IDisposable? ownedContent = null,
            string apiKey = "",
            MistralResponseObservation? observation = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _ownedContent = ownedContent;
            _apiKey = apiKey ?? string.Empty;
            _observation = observation;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
                return 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (_currentOutput is not null)
                {
                    var remaining = _currentOutput.Length - _currentOutputOffset;
                    var toCopy = Math.Min(remaining, buffer.Length);
                    _currentOutput.AsSpan(_currentOutputOffset, toCopy).CopyTo(buffer.Span);
                    _currentOutputOffset += toCopy;
                    if (_currentOutputOffset >= _currentOutput.Length)
                    {
                        _currentOutput = null;
                        _currentOutputOffset = 0;
                    }
                    return toCopy;
                }

                if (_pendingChunks.Count > 0)
                {
                    _currentOutput = _pendingChunks.Dequeue();
                    _currentOutputOffset = 0;
                    continue;
                }

                if (_eof)
                    return 0;

                if (_readOffset >= _readLength)
                {
                    _readOffset = 0;
                    try
                    {
                        _readLength = await _inner.ReadAsync(_readBuffer, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException)
                    {
                        // A disconnected HTTP body can surface as IOException/HttpRequestException
                        // instead of a clean zero-byte read. Keep the raw transport exception and
                        // its potentially sensitive messages out of the public error contract.
                        throw new MistralApiException(
                            "Mistral SSE stream was interrupted while reading.",
                            isTransientStreamError: true);
                    }

                    if (_readLength == 0)
                    {
                        _eof = true;
                        // Only a fully framed event is dispatched. Processing an unterminated
                        // leftover buffer here could turn a truncated response.completed frame
                        // into a valid terminal event and release buffered tool calls.
                        if (!_sawCompleted && !_sawIncomplete)
                        {
                            throw new MistralApiException(
                                "Mistral SSE stream ended prematurely before a terminal response event.",
                                isTransientStreamError: true);
                        }

                        if (_pendingChunks.Count > 0)
                            continue;
                        return 0;
                    }
                }

                ConsumeReadBuffer();
            }
        }

        private void ConsumeReadBuffer()
        {
            while (_readOffset < _readLength)
            {
                var b = _readBuffer[_readOffset++];

                if (_oversizedEvent)
                {
                    _pendingChunks.Enqueue([b]);
                    if (AdvanceLineBoundary(b))
                    {
                        _oversizedEvent = false;
                        ResetEventState();
                    }
                    continue;
                }

                if (_eventBuffer.WrittenCount + 1 > MaxEventBytes)
                {
                    // Chunk-boundary-independent cap: flush accumulated bytes verbatim and pass
                    // through the remainder of this oversized event until its blank-line boundary.
                    if (_eventBuffer.WrittenCount > 0)
                    {
                        _pendingChunks.Enqueue(_eventBuffer.WrittenSpan.ToArray());
                        _eventBuffer.Clear();
                    }
                    _oversizedEvent = true;
                    _pendingChunks.Enqueue([b]);
                    if (AdvanceLineBoundary(b))
                    {
                        _oversizedEvent = false;
                        ResetEventState();
                    }
                    continue;
                }

                _eventBuffer.Write([b]);

                if (AdvanceLineBoundary(b))
                {
                    ProcessCompleteEvent(_eventBuffer.WrittenSpan);
                    _eventBuffer.Clear();
                    ResetEventState();
                    return;
                }
            }
        }

        /// <summary>
        /// Tracks SSE line endings (<c>\r\n</c>, <c>\n</c>, bare <c>\r</c>) and returns
        /// <see langword="true"/> when a blank line terminates the current SSE event.
        /// </summary>
        private bool AdvanceLineBoundary(byte b)
        {
            if (b == (byte)'\n')
            {
                if (_lastWasCr)
                {
                    // Second byte of \r\n; line ending was already counted on \r.
                    _lastWasCr = false;
                    return false;
                }

                var isBlankLine = !_lineHasContent;
                _lineHasContent = false;
                return isBlankLine;
            }

            if (b == (byte)'\r')
            {
                _lastWasCr = true;
                var isBlankLine = !_lineHasContent;
                _lineHasContent = false;
                return isBlankLine;
            }

            _lastWasCr = false;
            _lineHasContent = true;
            return false;
        }

        private void ResetEventState()
        {
            // Keep _lastWasCr intact so the trailing '\n' of a '\r\n\r\n' event boundary is
            // recognized as the second half of '\r\n' rather than a stray blank line.
            _lineHasContent = false;
            _dataLineCount = 0;
        }

        private void ProcessCompleteEvent(ReadOnlySpan<byte> rawEvent)
        {
            if (rawEvent.IsEmpty)
                return;

            // Count data: lines and check whether JSON inspection is needed.
            var needsInspect = NeedsJsonInspection(rawEvent);
            if (!needsInspect)
            {
                _pendingChunks.Enqueue(rawEvent.ToArray());
                return;
            }

            var text = Encoding.UTF8.GetString(rawEvent);
            var nonDataLines = new List<string>();
            var dataParts = new List<string>();
            string? eventFieldName = null;

            foreach (var rawLine in SplitSseLines(text))
            {
                if (rawLine.Length == 0 || rawLine[0] == ':')
                    continue;

                var colon = rawLine.IndexOf(':');
                var field = colon < 0 ? rawLine : rawLine[..colon];
                var value = colon < 0 ? string.Empty : rawLine[(colon + 1)..];
                if (value.Length > 0 && value[0] == ' ')
                    value = value[1..];

                if (string.Equals(field, "data", StringComparison.Ordinal))
                {
                    dataParts.Add(value);
                }
                else
                {
                    if (string.Equals(field, "event", StringComparison.Ordinal))
                        eventFieldName = value;
                    nonDataLines.Add(rawLine);
                }
            }

            if (dataParts.Count == 0)
            {
                _pendingChunks.Enqueue(rawEvent.ToArray());
                return;
            }

            var joinedData = string.Join('\n', dataParts).Trim();
            if (joinedData.Length == 0 || string.Equals(joinedData, "[DONE]", StringComparison.Ordinal))
            {
                _pendingChunks.Enqueue(rawEvent.ToArray());
                return;
            }

            JsonNode? node;
            try
            {
                node = JsonNode.Parse(joinedData);
            }
            catch (JsonException)
            {
                // If an event: error line carried non-JSON text, still fail safely.
                if (string.Equals(eventFieldName, "error", StringComparison.OrdinalIgnoreCase))
                {
                    throw FormatStructuredApiException(null, "stream_error", null, joinedData, _apiKey, isFromSseStream: true);
                }
                _pendingChunks.Enqueue(rawEvent.ToArray());
                return;
            }

            if (node is not JsonObject root)
            {
                _pendingChunks.Enqueue(rawEvent.ToArray());
                return;
            }

            var eventType = root["type"] is JsonValue tv && tv.TryGetValue<string>(out var t) ? t : eventFieldName;
            // The SSE event field is authoritative for failure frames. A provider payload must
            // not be able to disguise event: error as an ordinary response event by adding its
            // own "type" property.
            if (string.Equals(eventFieldName, "error", StringComparison.OrdinalIgnoreCase))
                eventType = "error";
            else if (string.Equals(eventFieldName, "response.failed", StringComparison.OrdinalIgnoreCase))
                eventType = "response.failed";

            if (string.Equals(eventType, "error", StringComparison.OrdinalIgnoreCase))
            {
                var nestedError = root["error"] as JsonObject;
                ExtractStructuredErrorFieldsFromNode(nestedError ?? root, out var et, out var ec, out var em);
                // When root["error"] is absent, root["type"] is just the SSE event name ("error");
                // prefer an explicit code or "stream_error" for clearer diagnostics.
                if (nestedError is null && string.Equals(et, "error", StringComparison.OrdinalIgnoreCase))
                    et = null;
                throw FormatStructuredApiException(
                    null, et ?? ec ?? "stream_error", ec, em ?? "Mistral stream returned an error event.", _apiKey,
                    isFromSseStream: true);
            }

            if (string.Equals(eventType, "response.failed", StringComparison.OrdinalIgnoreCase))
            {
                var errObj = (root["response"] as JsonObject)?["error"] as JsonObject ?? root["error"] as JsonObject;
                ExtractStructuredErrorFieldsFromNode(errObj, out var et, out var ec, out var em);
                throw FormatStructuredApiException(
                    null, et ?? "response_failed", ec, em ?? "Mistral response failed.", _apiKey,
                    isFromSseStream: true);
            }

            if (string.Equals(eventType, "response.output_item.added", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(eventType, "response.output_item.done", StringComparison.OrdinalIgnoreCase))
            {
                if (root["item"] is JsonObject itemObj &&
                    itemObj["type"] is JsonValue itv &&
                    itv.TryGetValue<string>(out var itemType) &&
                    string.Equals(itemType, "function_call", StringComparison.OrdinalIgnoreCase))
                {
                    _sawToolCall = true;
                }
            }

            var modified = NormalizeTimestampProperties(root);
            if (root["response"] is JsonObject nestedResponse)
            {
                modified |= NormalizeTimestampProperties(nestedResponse);

                if (string.Equals(eventType, "response.completed", StringComparison.OrdinalIgnoreCase))
                {
                    var respStatus = nestedResponse["status"] is JsonValue rsv && rsv.TryGetValue<string>(out var rs) ? rs : null;
                    if (string.Equals(respStatus, "failed", StringComparison.OrdinalIgnoreCase))
                    {
                        ExtractStructuredErrorFieldsFromNode(nestedResponse["error"] as JsonObject, out var et, out var ec, out var em);
                        throw FormatStructuredApiException(
                            null, et ?? "response_failed", ec, em ?? "Mistral response failed.", _apiKey,
                            isFromSseStream: true);
                    }

                    _sawCompleted = true;
                }
                else if (string.Equals(eventType, "response.incomplete", StringComparison.OrdinalIgnoreCase))
                {
                    if (_sawToolCall || ContainsFunctionCall(nestedResponse["output"] as JsonArray))
                    {
                        throw new MistralApiException(
                            "Mistral stream ended with status 'incomplete' while emitting tool call(s).");
                    }

                    _sawIncomplete = true;
                    if (_observation is not null)
                    {
                        var reason = (nestedResponse["incomplete_details"] as JsonObject)?["reason"] is JsonValue rv && rv.TryGetValue<string>(out var r)
                            ? r
                            : "incomplete";
                        _observation.IncompleteReason = reason;
                    }
                }
            }
            else if (string.Equals(eventType, "response.completed", StringComparison.OrdinalIgnoreCase))
            {
                _sawCompleted = true;
            }
            else if (string.Equals(eventType, "response.incomplete", StringComparison.OrdinalIgnoreCase))
            {
                if (_sawToolCall)
                {
                    throw new MistralApiException(
                        "Mistral stream ended with status 'incomplete' while emitting tool call(s).");
                }
                _sawIncomplete = true;
                if (_observation is not null)
                    _observation.IncompleteReason = "incomplete";
            }

            // Re-serialize if timestamps were truncated OR if a multi-line / non-LF event was normalized.
            if (!modified && dataParts.Count == 1 && !rawEvent.Contains((byte)'\r'))
            {
                _pendingChunks.Enqueue(rawEvent.ToArray());
                return;
            }

            var sb = new StringBuilder();
            foreach (var line in nonDataLines)
                sb.Append(line).Append('\n');
            sb.Append("data: ").Append(root.ToJsonString()).Append("\n\n");
            _pendingChunks.Enqueue(Encoding.UTF8.GetBytes(sb.ToString()));
        }

        private bool NeedsJsonInspection(ReadOnlySpan<byte> rawEvent)
        {
            // Count data: lines quickly at byte level; any multi-line data: event needs joining + parsing.
            _dataLineCount = 0;
            var atLineStart = true;
            for (var i = 0; i < rawEvent.Length; i++)
            {
                var b = rawEvent[i];
                if (atLineStart && i + 5 <= rawEvent.Length &&
                    rawEvent[i] == (byte)'d' && rawEvent[i + 1] == (byte)'a' &&
                    rawEvent[i + 2] == (byte)'t' && rawEvent[i + 3] == (byte)'a' &&
                    rawEvent[i + 4] == (byte)':')
                {
                    _dataLineCount++;
                    if (_dataLineCount > 1)
                        return true;
                }

                atLineStart = b is (byte)'\n' or (byte)'\r';
            }

            if (_dataLineCount == 0)
                return false;

            return rawEvent.IndexOf(CreatedAtBytes) >= 0 ||
                   rawEvent.IndexOf(CompletedAtBytes) >= 0 ||
                   rawEvent.IndexOf(ResponseCompletedBytes) >= 0 ||
                   rawEvent.IndexOf(ResponseFailedBytes) >= 0 ||
                   rawEvent.IndexOf(ResponseIncompleteBytes) >= 0 ||
                   rawEvent.IndexOf(FunctionCallBytes) >= 0 ||
                   rawEvent.IndexOf(ErrorEventBytes) >= 0;
        }

        private static List<string> SplitSseLines(string text)
        {
            var lines = new List<string>();
            var start = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '\r')
                {
                    lines.Add(text[start..i]);
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                        i++;
                    start = i + 1;
                }
                else if (c == '\n')
                {
                    lines.Add(text[start..i]);
                    start = i + 1;
                }
            }
            if (start < text.Length)
                lines.Add(text[start..]);
            return lines;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                try { _inner.Dispose(); }
                finally { _ownedContent?.Dispose(); }
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                try { await _inner.DisposeAsync().ConfigureAwait(false); }
                finally { _ownedContent?.Dispose(); }
            }
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
