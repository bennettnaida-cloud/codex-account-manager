using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexAccountManager;

internal sealed record CapacityRelayPeekResult(
    bool IsPreCommitOverload,
    string? OverloadReason,
    bool SawTerminalFailure,
    string? ErrorCode,
    string? ErrorType,
    string? ErrorMessage,
    byte[] BufferedBytes,
    bool UpstreamReachedEof);

/// <summary>
/// Pre-commit capacity overload fast-retry and Retry-After capping policy
/// (aligned with codex-capacity-relay / business-workspace-console).
/// Strictly isolates transient model/server capacity overload from account quota,
/// billing, authentication, or malformed-request errors.
/// </summary>
internal static class CapacityRelayPolicy
{
    internal const int DefaultMaxRetries = 6;
    internal const int DefaultRetryAfterCapSeconds = 1;
    internal const int DefaultRetryAfterCapMilliseconds = 1000;
    internal const int DefaultPreCommitMaxBytes = 2 * 1024 * 1024;
    internal static readonly TimeSpan DefaultMaxElapsed = TimeSpan.FromSeconds(55);
    internal static readonly TimeSpan DefaultPreCommitPeekTimeout = TimeSpan.FromSeconds(45);

    private static readonly double[] DefaultDelaysSeconds = [0.3, 0.5, 0.7, 0.9, 1.0, 1.2];

    private static readonly HashSet<string> OverloadCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "server_is_overloaded",
        "server_overloaded",
        "overloaded_error",
        "policy_capacity_unavailable",
        "model_overloaded",
        "engine_overloaded",
        "service_unavailable",
        "service_unavailable_error"
    };

    private static readonly HashSet<string> NonRetryableCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "usage_limit_reached",
        "usage_limit_exceeded",
        "rate_limit_exceeded",
        "insufficient_quota",
        "insufficient_balance",
        "quota_exceeded",
        "billing_hard_limit_reached",
        "context_length_exceeded",
        "invalid_api_key",
        "invalid_token",
        "token_expired",
        "authentication_error",
        "invalid_request_error",
        "content_policy_violation",
        "model_not_found"
    };

    private static readonly HashSet<string> NonRetryableTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "invalid_request_error",
        "authentication_error",
        "permission_error",
        "not_found_error",
        "insufficient_quota",
        "billing_error",
        "content_policy_violation"
    };

    private static readonly HashSet<string> PreContentSseEventTypes = new(StringComparer.Ordinal)
    {
        "response.created",
        "response.in_progress",
        "response.queued",
        "response.metadata",
        "response.compaction.compacting"
    };

    private static readonly string[] OverloadMessageHints =
    [
        "at capacity",
        "currently overloaded",
        "server is overloaded",
        "servers are currently overloaded",
        "model is overloaded",
        "cpa upstream http 502",
        "cpa upstream http 503",
        "cpa upstream http 504",
        "cpa upstream http 529"
    ];

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static bool IsRetryableHttp5xx(HttpStatusCode status) =>
        (int)status is 500 or 502 or 503 or 504 or 529;

    internal static TimeSpan ComputeBackoffDelay(int retryIndex, double jitterRatio = 0.15)
    {
        var idx = Math.Clamp(retryIndex, 0, DefaultDelaysSeconds.Length - 1);
        var baseSec = DefaultDelaysSeconds[idx];
        if (jitterRatio > 0D)
        {
            var factor = 1.0D + ((Random.Shared.NextDouble() * 2.0D - 1.0D) * jitterRatio);
            baseSec = Math.Max(0.05D, baseSec * factor);
        }
        return TimeSpan.FromMilliseconds(Math.Max(50, (int)Math.Round(baseSec * 1000D)));
    }

    internal static bool CanFastRetry(int retriesDone, TimeSpan elapsed, TimeSpan plannedDelay) =>
        retriesDone < DefaultMaxRetries && (elapsed + plannedDelay) < DefaultMaxElapsed;

    internal static bool TryExtractErrorElement(JsonElement root, out JsonElement errorElement)
    {
        errorElement = default;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (root.TryGetProperty("error", out var directError) && directError.ValueKind == JsonValueKind.Object)
        {
            errorElement = directError;
            return true;
        }
        if (root.TryGetProperty("type", out var typeProp) &&
            typeProp.ValueKind == JsonValueKind.String &&
            typeProp.GetString() is "response.failed" or "error" &&
            root.TryGetProperty("response", out var respProp) &&
            respProp.ValueKind == JsonValueKind.Object &&
            respProp.TryGetProperty("error", out var nestedError) &&
            nestedError.ValueKind == JsonValueKind.Object)
        {
            errorElement = nestedError;
            return true;
        }
        return false;
    }

    internal static bool IsNonRetryableError(JsonElement errorElement)
    {
        if (errorElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (errorElement.TryGetProperty("retryable", out var retryableProp) &&
            retryableProp.ValueKind == JsonValueKind.False)
        {
            return true;
        }
        var code = ReadString(errorElement, "code");
        var type = ReadString(errorElement, "type");
        var message = ReadString(errorElement, "message");
        if (!string.IsNullOrEmpty(code) && NonRetryableCodes.Contains(code))
        {
            return true;
        }
        if (!string.IsNullOrEmpty(type) && NonRetryableTypes.Contains(type))
        {
            return true;
        }
        if (!string.IsNullOrEmpty(message))
        {
            if (message.Contains("usage limit", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("quota exceeded", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("insufficient quota", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("insufficient balance", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("billing", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool TryClassifyOverloadElement(JsonElement root, out string reason)
    {
        reason = string.Empty;
        if (!TryExtractErrorElement(root, out var err) || IsNonRetryableError(err))
        {
            return false;
        }

        var code = ReadString(err, "code");
        var type = ReadString(err, "type");
        var message = ReadString(err, "message");
        if (!string.IsNullOrEmpty(code) && OverloadCodes.Contains(code))
        {
            reason = code.ToLowerInvariant();
            return true;
        }
        if (string.Equals(type, "service_unavailable_error", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "overloaded_error", StringComparison.OrdinalIgnoreCase))
        {
            reason = (!string.IsNullOrEmpty(code) ? code : type)!.ToLowerInvariant();
            return true;
        }
        if (!string.IsNullOrEmpty(message))
        {
            foreach (var hint in OverloadMessageHints)
            {
                if (message.Contains(hint, StringComparison.OrdinalIgnoreCase))
                {
                    reason = !string.IsNullOrEmpty(code) ? code.ToLowerInvariant() : "overloaded_msg";
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Classifies non-2xx HTTP responses for transient capacity fast retry.
    /// Note: on 5xx with a structured JSON error carrying an unrelated code (such as
    /// <c>temporary_failure</c> in generic relay fixtures), only explicit overload codes/hints
    /// or unstructured/empty 5xx gateway errors are classified as capacity overload so normal
    /// CPA fault cooldown semantics remain intact for generic backend faults.
    /// </summary>
    internal static bool TryClassifyHttpOverload(
        HttpStatusCode status,
        ReadOnlySpan<byte> body,
        out string reason)
    {
        reason = string.Empty;
        var statusCode = (int)status;
        if (IsRetryableHttp5xx(status))
        {
            if (body.IsEmpty)
            {
                reason = $"http_{statusCode}";
                return true;
            }
            try
            {
                using var doc = JsonDocument.Parse(body.ToArray());
                if (TryExtractErrorElement(doc.RootElement, out var err5xx))
                {
                    if (IsNonRetryableError(err5xx))
                    {
                        return false;
                    }
                    if (TryClassifyOverloadElement(doc.RootElement, out var ovReason))
                    {
                        reason = ovReason;
                        return true;
                    }
                    var explicitCode = ReadString(err5xx, "code");
                    var explicitMsg = ReadString(err5xx, "message");
                    if (!string.IsNullOrEmpty(explicitCode))
                    {
                        return false;
                    }
                    if (string.IsNullOrEmpty(explicitMsg))
                    {
                        reason = $"http_{statusCode}";
                        return true;
                    }
                    return false;
                }
            }
            catch (JsonException)
            {
                var text = Encoding.UTF8.GetString(body);
                if (text.Contains("usage_limit", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("quota_exceeded", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("billing", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                reason = $"http_{statusCode}";
                return true;
            }
            reason = $"http_{statusCode}";
            return true;
        }

        if (status != HttpStatusCode.TooManyRequests || body.IsEmpty)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(body.ToArray());
            if (TryClassifyOverloadElement(doc.RootElement, out var ov429))
            {
                reason = $"http_429_{ov429}";
                return true;
            }
        }
        catch (JsonException)
        {
            var text = Encoding.UTF8.GetString(body);
            if (text.Contains("usage_limit", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("quota_exceeded", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("billing", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (text.Contains("server_is_overloaded", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("at capacity", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("currently overloaded", StringComparison.OrdinalIgnoreCase))
            {
                reason = "http_429_overloaded_text";
                return true;
            }
        }

        return false;
    }

    internal static bool IsPreludeOnlySseFrame(ReadOnlySpan<byte> rawFrame)
    {
        if (rawFrame.IsEmpty || LocalPatGatewayHost.IsKeepAliveSseFrame(rawFrame))
        {
            return true;
        }

        var payloads = LocalPatGatewayHost.ExtractSseFrameJsonPayloads(rawFrame);
        if (payloads.Count == 0)
        {
            return false;
        }

        foreach (var payload in payloads)
        {
            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }
                var kind = ReadString(root, "type") ?? string.Empty;
                if (PreContentSseEventTypes.Contains(kind))
                {
                    continue;
                }
                if (string.Equals(kind, "response.output_item.added", StringComparison.Ordinal) &&
                    root.TryGetProperty("item", out var item) &&
                    item.ValueKind == JsonValueKind.Object &&
                    ReadString(item, "type") is "message" or "reasoning" &&
                    IsEmptyJsonArrayOrMissing(item, "content") &&
                    IsEmptyJsonArrayOrMissing(item, "summary"))
                {
                    continue;
                }
                if (kind is "response.content_part.added" or "response.reasoning_summary_part.added" &&
                    root.TryGetProperty("part", out var part) &&
                    part.ValueKind == JsonValueKind.Object &&
                    ReadString(part, "type") is "output_text" or "summary_text" &&
                    string.IsNullOrEmpty(ReadString(part, "text")))
                {
                    continue;
                }
                return false;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return true;
    }

    internal static bool TryClassifySseFrameOverload(
        ReadOnlySpan<byte> rawFrame,
        out string reason,
        out string? errorCode,
        out string? errorType,
        out string? errorMessage,
        out bool sawTerminalFailure)
    {
        reason = string.Empty;
        errorCode = null;
        errorType = null;
        errorMessage = null;
        sawTerminalFailure = false;

        if (rawFrame.IsEmpty || LocalPatGatewayHost.IsKeepAliveSseFrame(rawFrame))
        {
            return false;
        }

        var payloads = LocalPatGatewayHost.ExtractSseFrameJsonPayloads(rawFrame);
        foreach (var payload in payloads)
        {
            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var evType = ReadString(root, "type") ?? string.Empty;
                if (evType is "response.failed" or "error" || root.TryGetProperty("error", out _))
                {
                    sawTerminalFailure = true;
                    if (TryExtractErrorElement(root, out var err))
                    {
                        errorCode = ReadString(err, "code");
                        errorType = ReadString(err, "type");
                        errorMessage = ReadString(err, "message");
                    }
                    if (TryClassifyOverloadElement(root, out var ovReason))
                    {
                        reason = ovReason;
                        return true;
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        return false;
    }

    /// <summary>
    /// Buffers up to 2 MiB of pre-content handshake SSE frames before downstream headers
    /// are committed. Stops immediately upon seeing either a terminal overload/error frame
    /// or the first substantive content generation event.
    /// </summary>
    internal static async Task<CapacityRelayPeekResult> PeekSsePreCommitAsync(
        Stream upstreamStream,
        TimeSpan peekTimeout,
        CancellationToken cancellationToken,
        int maxPreCommitBytes = DefaultPreCommitMaxBytes)
    {
        using var peekCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        peekCts.CancelAfter(peekTimeout);

        var buffered = new MemoryStream(8192);
        var frameBuf = new List<byte>(4096);
        var readBuf = new byte[16 * 1024];
        var isOverload = false;
        string? overloadReason = null;
        var sawTerminalFailure = false;
        string? errCode = null;
        string? errType = null;
        string? errMsg = null;

        // Returns true to stop buffering and commit/retry immediately.
        bool InspectFrame(ReadOnlySpan<byte> rawFrame)
        {
            if (rawFrame.IsEmpty || LocalPatGatewayHost.IsKeepAliveSseFrame(rawFrame))
            {
                return false;
            }
            if (TryClassifySseFrameOverload(
                    rawFrame,
                    out var reason,
                    out var fCode,
                    out var fType,
                    out var fMsg,
                    out var terminal))
            {
                isOverload = true;
                overloadReason = reason;
                sawTerminalFailure = true;
                errCode = fCode;
                errType = fType;
                errMsg = fMsg;
                return true;
            }
            if (terminal)
            {
                sawTerminalFailure = true;
                errCode = fCode;
                errType = fType;
                errMsg = fMsg;
                return true;
            }
            if (IsPreludeOnlySseFrame(rawFrame))
            {
                return false;
            }
            // First substantive generation event reached -> commit downstream immediately!
            return true;
        }

        while (true)
        {
            int read;
            try
            {
                read = await upstreamStream.ReadAsync(readBuf, peekCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new CapacityRelayPeekResult(
                    IsPreCommitOverload: false,
                    OverloadReason: null,
                    SawTerminalFailure: false,
                    ErrorCode: null,
                    ErrorType: null,
                    ErrorMessage: null,
                    BufferedBytes: buffered.ToArray(),
                    UpstreamReachedEof: false);
            }

            if (read == 0)
            {
                if (frameBuf.Count > 0)
                {
                    InspectFrame(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(frameBuf));
                    frameBuf.Clear();
                }
                return new CapacityRelayPeekResult(
                    IsPreCommitOverload: isOverload,
                    OverloadReason: overloadReason,
                    SawTerminalFailure: sawTerminalFailure,
                    ErrorCode: errCode,
                    ErrorType: errType,
                    ErrorMessage: errMsg,
                    BufferedBytes: buffered.ToArray(),
                    UpstreamReachedEof: true);
            }

            buffered.Write(readBuf, 0, read);
            var decided = false;
            for (var i = 0; i < read; i++)
            {
                var b = readBuf[i];
                frameBuf.Add(b);
                if (!decided &&
                    (b == (byte)'\n' || b == (byte)'\r') &&
                    LocalPatGatewayHost.EndsWithSseFrameBoundary(frameBuf))
                {
                    if (InspectFrame(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(frameBuf)))
                    {
                        decided = true;
                    }
                    frameBuf.Clear();
                }
            }

            if (decided || buffered.Length >= maxPreCommitBytes)
            {
                return new CapacityRelayPeekResult(
                    IsPreCommitOverload: isOverload,
                    OverloadReason: overloadReason,
                    SawTerminalFailure: sawTerminalFailure,
                    ErrorCode: errCode,
                    ErrorType: errType,
                    ErrorMessage: errMsg,
                    BufferedBytes: buffered.ToArray(),
                    UpstreamReachedEof: false);
            }
        }
    }

    internal static void CapDownstreamOverloadHeaders(
        HttpResponseHeaders upstreamHeaders,
        HttpListenerResponse downstream,
        int capSeconds = DefaultRetryAfterCapSeconds)
    {
        double? existingSec = null;
        double? existingMs = null;
        if (upstreamHeaders.TryGetValues("Retry-After", out var raValues))
        {
            existingSec = TryParseDelaySeconds(raValues.FirstOrDefault());
        }
        if (upstreamHeaders.TryGetValues("Retry-After-Ms", out var msValues) ||
            upstreamHeaders.TryGetValues("x-ms-retry-after-ms", out msValues))
        {
            existingMs = TryParseNonNegativeNumber(msValues.FirstOrDefault());
        }

        var (cappedSec, cappedMs) = ComputeCappedRetryAfterPair(existingSec, existingMs, capSeconds);
        downstream.Headers["Retry-After"] = cappedSec;
        downstream.Headers["Retry-After-Ms"] = cappedMs;
    }

    internal static bool TryRewriteJsonOverloadRetryAfter(
        ReadOnlySpan<byte> rawBody,
        out byte[] rewrittenBody,
        int capSeconds = DefaultRetryAfterCapSeconds)
    {
        rewrittenBody = Array.Empty<byte>();
        if (rawBody.IsEmpty)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody.ToArray());
            if (!TryClassifyOverloadElement(doc.RootElement, out _))
            {
                return false;
            }

            var node = JsonNode.Parse(rawBody.ToArray()) as JsonObject;
            if (node == null || !TryMutateOverloadNodeHeaders(node, capSeconds))
            {
                return false;
            }

            rewrittenBody = Encoding.UTF8.GetBytes(node.ToJsonString(CompactJsonOptions));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool TryRewriteSseFrameOverloadRetryAfter(
        ReadOnlySpan<byte> rawFrame,
        out byte[] rewrittenFrame,
        int capSeconds = DefaultRetryAfterCapSeconds)
    {
        rewrittenFrame = Array.Empty<byte>();
        if (rawFrame.IsEmpty || LocalPatGatewayHost.IsKeepAliveSseFrame(rawFrame))
        {
            return false;
        }

        var frameText = Encoding.UTF8.GetString(rawFrame);
        if (!frameText.Contains("overloaded", StringComparison.OrdinalIgnoreCase) &&
            !frameText.Contains("capacity", StringComparison.OrdinalIgnoreCase) &&
            !frameText.Contains("service_unavailable", StringComparison.OrdinalIgnoreCase) &&
            !frameText.Contains("\\u", StringComparison.Ordinal))
        {
            return false;
        }

        var payloads = LocalPatGatewayHost.ExtractSseFrameJsonPayloads(rawFrame);
        if (payloads.Count != 1)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(payloads[0]);
            if (!TryClassifyOverloadElement(doc.RootElement, out _))
            {
                return false;
            }

            var node = JsonNode.Parse(payloads[0]) as JsonObject;
            if (node == null || !TryMutateOverloadNodeHeaders(node, capSeconds))
            {
                return false;
            }

            var sb = new StringBuilder(rawFrame.Length + 64);
            var normalized = frameText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            foreach (var line in normalized.Split('\n'))
            {
                if (line.Length == 0 || line.StartsWith("data:", StringComparison.Ordinal))
                {
                    continue;
                }
                sb.Append(line).Append('\n');
            }
            sb.Append("data: ").Append(node.ToJsonString(CompactJsonOptions)).Append("\n\n");
            rewrittenFrame = Encoding.UTF8.GetBytes(sb.ToString());
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static byte[] RewriteBufferedSseOverloadFrames(
        ReadOnlySpan<byte> bufferedSse,
        int capSeconds = DefaultRetryAfterCapSeconds)
    {
        if (bufferedSse.IsEmpty)
        {
            return Array.Empty<byte>();
        }

        var rewriter = new SseStreamOverloadRewriter(capSeconds);
        using var output = new MemoryStream(bufferedSse.Length + 64);
        rewriter.ProcessChunk(bufferedSse, output);
        rewriter.FlushRemainder(output);
        return output.ToArray();
    }

    internal sealed class SseStreamOverloadRewriter(int capSeconds = DefaultRetryAfterCapSeconds)
    {
        private const int MaxFrameBytes = 512 * 1024;
        private readonly List<byte> _frameBuf = new(4096);

        public void ProcessChunk(ReadOnlySpan<byte> chunk, Stream output)
        {
            for (var i = 0; i < chunk.Length; i++)
            {
                var b = chunk[i];
                _frameBuf.Add(b);
                if ((b == (byte)'\n' || b == (byte)'\r') &&
                    LocalPatGatewayHost.EndsWithSseFrameBoundary(_frameBuf))
                {
                    EmitCompletedFrame(output);
                }
                else if (_frameBuf.Count >= MaxFrameBytes)
                {
                    var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_frameBuf);
                    output.Write(span);
                    _frameBuf.Clear();
                }
            }
        }

        public void FlushRemainder(Stream output)
        {
            if (_frameBuf.Count == 0)
            {
                return;
            }
            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_frameBuf);
            if (TryRewriteSseFrameOverloadRetryAfter(span, out var rewritten, capSeconds))
            {
                output.Write(rewritten);
            }
            else
            {
                output.Write(span);
            }
            _frameBuf.Clear();
        }

        private void EmitCompletedFrame(Stream output)
        {
            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_frameBuf);
            if (TryRewriteSseFrameOverloadRetryAfter(span, out var rewritten, capSeconds))
            {
                output.Write(rewritten);
            }
            else
            {
                output.Write(span);
            }
            _frameBuf.Clear();
        }
    }

    private static bool TryMutateOverloadNodeHeaders(JsonObject root, int capSeconds)
    {
        var evType = root["type"]?.GetValue<string>() ?? string.Empty;
        if (root["error"] is JsonObject errObj)
        {
            errObj["headers"] = BuildCappedHeadersObject(errObj["headers"] as JsonObject, capSeconds);
            if (root["headers"] is JsonObject topHeaders)
            {
                root["headers"] = BuildCappedHeadersObject(topHeaders, capSeconds);
            }
            return true;
        }
        if (string.Equals(evType, "response.failed", StringComparison.Ordinal) &&
            root["response"] is JsonObject respObj &&
            respObj["error"] is JsonObject nestedErr)
        {
            nestedErr["headers"] = BuildCappedHeadersObject(nestedErr["headers"] as JsonObject, capSeconds);
            if (respObj["headers"] is JsonObject respHeaders)
            {
                respObj["headers"] = BuildCappedHeadersObject(respHeaders, capSeconds);
            }
            return true;
        }
        return false;
    }

    private static JsonObject BuildCappedHeadersObject(JsonObject? source, int capSeconds)
    {
        var result = new JsonObject();
        double? existingSec = null;
        double? existingMs = null;
        if (source != null)
        {
            foreach (var kv in source)
            {
                var keyLower = kv.Key.ToLowerInvariant();
                if (keyLower == "retry-after")
                {
                    existingSec = TryParseDelaySeconds(kv.Value?.ToString());
                    continue;
                }
                if (keyLower is "retry-after-ms" or "x-ms-retry-after-ms")
                {
                    existingMs = TryParseNonNegativeNumber(kv.Value?.ToString());
                    continue;
                }
                result[kv.Key] = kv.Value?.DeepClone();
            }
        }

        var (cappedSec, cappedMs) = ComputeCappedRetryAfterPair(existingSec, existingMs, capSeconds);
        result["retry-after"] = cappedSec;
        result["retry-after-ms"] = cappedMs;
        return result;
    }

    private static (string Seconds, string Milliseconds) ComputeCappedRetryAfterPair(
        double? existingSec,
        double? existingMs,
        int capSeconds)
    {
        var capMs = capSeconds * 1000D;
        if (!existingSec.HasValue && existingMs.HasValue && existingMs.Value <= capMs)
        {
            existingSec = existingMs.Value / 1000D;
        }
        else if (!existingMs.HasValue && existingSec.HasValue && existingSec.Value <= capSeconds)
        {
            existingMs = existingSec.Value * 1000D;
        }

        var finalSec = existingSec.HasValue && existingSec.Value <= capSeconds
            ? ((int)Math.Ceiling(existingSec.Value)).ToString(CultureInfo.InvariantCulture)
            : capSeconds.ToString(CultureInfo.InvariantCulture);
        var finalMs = existingMs.HasValue && existingMs.Value <= capMs
            ? ((int)Math.Round(existingMs.Value)).ToString(CultureInfo.InvariantCulture)
            : ((int)capMs).ToString(CultureInfo.InvariantCulture);
        return (finalSec, finalMs);
    }

    private static double? TryParseDelaySeconds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        var trimmed = raw.Trim();
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.IsFinite(num) &&
            num >= 0D)
        {
            return num;
        }
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
        {
            return Math.Max(0D, (dt - DateTimeOffset.UtcNow).TotalSeconds);
        }
        return null;
    }

    private static double? TryParseNonNegativeNumber(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.IsFinite(num) &&
            num >= 0D)
        {
            return num;
        }
        return null;
    }

    private static string? ReadString(JsonElement obj, string propertyName) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(propertyName, out var prop) &&
        prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim()
            : null;

    private static bool IsEmptyJsonArrayOrMissing(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        return prop.ValueKind == JsonValueKind.Array && prop.GetArrayLength() == 0;
    }

    internal static void ValidateSelfTest()
    {
        static void Require(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException("CapacityRelayPolicy self-test failed: " + message);
            }
        }

        var overloaded429 = Encoding.UTF8.GetBytes(
            """{"error":{"code":"server_is_overloaded","message":"Selected model is at capacity. Please try a different model.","headers":{"retry-after":"45"}}}""");
        Require(
            TryClassifyHttpOverload(HttpStatusCode.TooManyRequests, overloaded429, out var r1) &&
            r1 == "http_429_server_is_overloaded",
            "429 server_is_overloaded must be classified as overload.");

        var quota429 = Encoding.UTF8.GetBytes(
            """{"error":{"code":"usage_limit_reached","message":"You have hit your usage limit."}}""");
        Require(
            !TryClassifyHttpOverload(HttpStatusCode.TooManyRequests, quota429, out _),
            "429 usage_limit_reached must NEVER be classified as capacity overload.");

        var genericCpa503 = Encoding.UTF8.GetBytes("""{"error":{"code":"temporary_failure"}}""");
        Require(
            !TryClassifyHttpOverload(HttpStatusCode.ServiceUnavailable, genericCpa503, out _),
            "503 with explicit non-overload code temporary_failure must preserve standard CPA cooldown.");

        var empty503 = Array.Empty<byte>();
        Require(
            TryClassifyHttpOverload(HttpStatusCode.ServiceUnavailable, empty503, out var r503) && r503 == "http_503",
            "Empty 503 must be classified as capacity overload.");

        Require(
            TryRewriteJsonOverloadRetryAfter(overloaded429, out var cappedJson),
            "JSON overload Retry-After rewrite must succeed.");
        using (var doc = JsonDocument.Parse(cappedJson))
        {
            var hdrs = doc.RootElement.GetProperty("error").GetProperty("headers");
            Require(
                hdrs.GetProperty("retry-after").GetString() == "1" &&
                hdrs.GetProperty("retry-after-ms").GetString() == "1000",
                "JSON Retry-After must be capped to 1s / 1000ms.");
        }

        var sseOverload = Encoding.UTF8.GetBytes(
            "event: response.failed\n" +
            "data: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":{\"code\":\"server_is_overloaded\",\"message\":\"Selected model is at capacity.\"}}}\n\n");
        var preStream = new MemoryStream(
            Encoding.UTF8.GetBytes(
                "event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_1\"}}\n\n" +
                ": keepalive\n\n")
            .Concat(sseOverload)
            .ToArray());
        var peek = PeekSsePreCommitAsync(preStream, TimeSpan.FromSeconds(5), CancellationToken.None)
            .GetAwaiter().GetResult();
        Require(
            peek.IsPreCommitOverload && peek.OverloadReason == "server_is_overloaded",
            "Pre-commit SSE overload after response.created must trigger fast retry.");

        var normalSse = Encoding.UTF8.GetBytes(
            "event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_2\"}}\n\n" +
            "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"Hi\"}\n\n");
        var normalPeek = PeekSsePreCommitAsync(new MemoryStream(normalSse), TimeSpan.FromSeconds(5), CancellationToken.None)
            .GetAwaiter().GetResult();
        Require(
            !normalPeek.IsPreCommitOverload && !normalPeek.SawTerminalFailure && normalPeek.BufferedBytes.Length == normalSse.Length,
            "Normal SSE delta must stop pre-commit buffering cleanly.");

        var rewrittenSse = RewriteBufferedSseOverloadFrames(sseOverload);
        var rewrittenText = Encoding.UTF8.GetString(rewrittenSse);
        Require(
            rewrittenText.Contains("\"retry-after\":\"1\"", StringComparison.Ordinal) &&
            rewrittenText.Contains("\"retry-after-ms\":\"1000\"", StringComparison.Ordinal),
            "SSE overload frame must inject capped retry-after headers.");
    }
}
