using System.Net;
using System.Text;
using System.Text.Json;

namespace CodexAccountManager;

internal sealed partial class LocalPatGatewayHost
{
    private const int CompactionSseBufferMaxBytes = 16 * 1024 * 1024;
    private const int CompactionV2MaxRetries = 2;
    private const int CompatiblePreOutputMaxRetries = 2;
    private const int CompatibleSsePreludeMaxBytes = 64 * 1024;
    private static readonly TimeSpan CompactionSseKeepAliveInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CompactionSseIdleTimeout = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan CompactionSseAttemptTimeout = TimeSpan.FromSeconds(300);
    private static readonly TimeSpan GeneralSseStallTimeout = TimeSpan.FromSeconds(360);
    private static readonly TimeSpan CompatibleSsePreludePeekTimeout = TimeSpan.FromSeconds(25);
    private static readonly byte[] CompactionTriggerMarkerBytes =
        Encoding.UTF8.GetBytes("compaction_trigger");
    private static readonly byte[] CompactionKeepAliveCommentBytes =
        Encoding.UTF8.GetBytes(": gateway-compacting\n\n");

    private static bool IsCompatibleSearchRequest(Uri? incoming) =>
        incoming?.AbsolutePath.Equals(
            "/backend-api/codex/alpha/search",
            StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsEventStreamContentType(string? contentType) =>
        !string.IsNullOrWhiteSpace(contentType) &&
        contentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);

    internal static bool IsRemoteCompactionV2Request(Uri? incoming, byte[]? bodyBytes)
    {
        if (incoming == null ||
            !incoming.AbsolutePath.Equals(
                "/backend-api/codex/responses",
                StringComparison.OrdinalIgnoreCase) ||
            bodyBytes is not { Length: > 0 } ||
            bodyBytes.AsSpan().IndexOf(CompactionTriggerMarkerBytes) < 0)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(bodyBytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 256
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            if (root.TryGetProperty("stream", out var streamElement) &&
                streamElement.ValueKind == JsonValueKind.False)
            {
                return false;
            }
            if (!root.TryGetProperty("input", out var inputElement) ||
                inputElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            JsonElement? lastItem = null;
            foreach (var item in inputElement.EnumerateArray())
            {
                lastItem = item;
            }

            return lastItem is { ValueKind: JsonValueKind.Object } itemObj &&
                   itemObj.TryGetProperty("type", out var typeElement) &&
                   typeElement.ValueKind == JsonValueKind.String &&
                   string.Equals(
                       typeElement.GetString(),
                       "compaction_trigger",
                       StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static byte[] RewriteCompatibleApiSearchRequestBody(
        ReadOnlySpan<byte> body,
        string defaultModel,
        IReadOnlySet<string>? allowedModels = null)
    {
        if (body.IsEmpty ||
            string.IsNullOrWhiteSpace(defaultModel) ||
            CodexCliService.GetCompatibleApiModelIdValidationError(defaultModel) != null)
        {
            return body.ToArray();
        }

        try
        {
            using var document = JsonDocument.Parse(body.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 256
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return body.ToArray();
            }

            var fallbackModel = defaultModel.Trim();
            using var output = new MemoryStream(body.Length + Math.Min(fallbackModel.Length + 32, 256));
            using (var writer = new Utf8JsonWriter(output))
            {
                writer.WriteStartObject();
                var wroteModel = false;
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("model"))
                    {
                        if (wroteModel)
                        {
                            continue;
                        }
                        wroteModel = true;
                        var candidate = property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString()?.Trim()
                            : null;
                        var useIncoming = !string.IsNullOrWhiteSpace(candidate) &&
                            CodexCliService.GetCompatibleApiModelIdValidationError(candidate) == null &&
                            (allowedModels == null || allowedModels.Contains(candidate));
                        writer.WriteString("model", useIncoming ? candidate! : fallbackModel);
                        continue;
                    }
                    property.WriteTo(writer);
                }
                if (!wroteModel)
                {
                    writer.WriteString("model", fallbackModel);
                }
                writer.WriteEndObject();
            }
            return output.ToArray();
        }
        catch (JsonException)
        {
            return body.ToArray();
        }
    }

    private static bool IsCompatibleSearchUnsupportedResponse(
        HttpResponseMessage response,
        ReadOnlySpan<byte> body)
    {
        if (response.StatusCode is HttpStatusCode.NotFound or
            HttpStatusCode.MethodNotAllowed or
            HttpStatusCode.NotImplemented)
        {
            return true;
        }

        if (response.StatusCode != HttpStatusCode.BadRequest || body.IsEmpty)
        {
            return false;
        }

        var text = Encoding.UTF8.GetString(body);
        if (text.Contains("missing_required_parameter", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("unknown_parameter", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return text.Contains("not_supported", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("unsupported endpoint", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("unknown path", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("unknown endpoint", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("invalid url", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("cannot post", StringComparison.OrdinalIgnoreCase);
    }

    private static GatewayCredential? TryResolveSharedOfficialOAuthForSearchFallback()
    {
        var sharedAuthPath = Path.Combine(
            CodexCliService.GetDefaultCodexHome(),
            "auth.json");
        return TryReadOfficialOAuthRotationCredential(
            sharedAuthPath,
            accountKey: "",
            displayName: "共享官方 OAuth");
    }

    private static byte[] BuildGatewaySseFailureFrame(string code, string message)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "response.failed",
            response = new
            {
                status = "failed",
                error = new
                {
                    code,
                    message
                }
            }
        });
        return Encoding.UTF8.GetBytes("event: response.failed\ndata: " + payload + "\n\n");
    }

    internal static bool IsKeepAliveSseFrame(ReadOnlySpan<byte> frame)
    {
        var hasEventOrData = false;
        var sawKeepAliveEventName = false;
        var sawNonKeepAlivePayload = false;
        var sawKeepAlivePayload = false;

        var remaining = frame;
        while (!remaining.IsEmpty)
        {
            var nl = remaining.IndexOf((byte)'\n');
            ReadOnlySpan<byte> line;
            if (nl >= 0)
            {
                line = remaining[..nl];
                remaining = remaining[(nl + 1)..];
            }
            else
            {
                line = remaining;
                remaining = ReadOnlySpan<byte>.Empty;
            }
            if (!line.IsEmpty && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }
            if (line.IsEmpty || line[0] == (byte)':')
            {
                continue;
            }

            if (line.StartsWith("event:"u8))
            {
                hasEventOrData = true;
                var eventName = Encoding.UTF8.GetString(line["event:".Length..]).Trim();
                if (eventName.Equals("keepalive", StringComparison.OrdinalIgnoreCase) ||
                    eventName.Equals("keep-alive", StringComparison.OrdinalIgnoreCase) ||
                    eventName.Equals("ping", StringComparison.OrdinalIgnoreCase))
                {
                    sawKeepAliveEventName = true;
                }
                else if (eventName.Length > 0)
                {
                    sawNonKeepAlivePayload = true;
                }
                continue;
            }

            if (line.StartsWith("data:"u8))
            {
                hasEventOrData = true;
                var raw = line["data:".Length..];
                while (!raw.IsEmpty && raw[0] == (byte)' ')
                {
                    raw = raw[1..];
                }
                if (raw.IsEmpty)
                {
                    continue;
                }
                if (TryGetSseJsonEventType(raw, out var jsonType) &&
                    (jsonType.Equals("keepalive", StringComparison.OrdinalIgnoreCase) ||
                     jsonType.Equals("keep-alive", StringComparison.OrdinalIgnoreCase) ||
                     jsonType.Equals("ping", StringComparison.OrdinalIgnoreCase)))
                {
                    sawKeepAlivePayload = true;
                }
                else
                {
                    sawNonKeepAlivePayload = true;
                }
            }
        }

        if (!hasEventOrData)
        {
            return true;
        }
        return !sawNonKeepAlivePayload && (sawKeepAliveEventName || sawKeepAlivePayload);
    }

    private static bool TryGetSseJsonEventType(ReadOnlySpan<byte> jsonBytes, out string eventType)
    {
        eventType = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(jsonBytes.ToArray());
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("type", out var typeProp) &&
                typeProp.ValueKind == JsonValueKind.String)
            {
                eventType = typeProp.GetString() ?? string.Empty;
                return eventType.Length > 0;
            }
        }
        catch (JsonException)
        {
        }
        return false;
    }

    private static bool FrameHasSubstantiveProgress(ReadOnlySpan<byte> frame) =>
        !IsKeepAliveSseFrame(frame);

    internal static bool EndsWithSseFrameBoundary(List<byte> frame)
    {
        var count = frame.Count;
        if (count < 2)
        {
            return false;
        }

        var last = frame[count - 1];
        var prev = frame[count - 2];
        if (last == (byte)'\n' && prev == (byte)'\n')
        {
            return true;
        }
        if (last == (byte)'\r' && prev == (byte)'\r')
        {
            return true;
        }
        if (count >= 3 &&
            last == (byte)'\n' &&
            prev == (byte)'\r' &&
            frame[count - 3] == (byte)'\n')
        {
            // Mixed boundary: LF line ending followed by CRLF blank line ("\n\r\n").
            return true;
        }
        if (count >= 4 &&
            last == (byte)'\n' &&
            prev == (byte)'\r' &&
            frame[count - 3] == (byte)'\n' &&
            frame[count - 4] == (byte)'\r')
        {
            return true;
        }
        return false;
    }

    private static bool HasNonWhitespaceEncryptedContent(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty("encrypted_content", out var enc) &&
        enc.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(enc.GetString());

    private static readonly byte[] EncryptedContentMarkerBytes =
        Encoding.UTF8.GetBytes("\"encrypted_content\"");

    internal static bool HasEncryptedInputMarker(ReadOnlySpan<byte> bodyBytes) =>
        !bodyBytes.IsEmpty && bodyBytes.IndexOf(EncryptedContentMarkerBytes) >= 0;

    internal static bool IsAutoCompressRejectedSseFailure(
        string? errorCode,
        string? errorType,
        string? errorMessage)
    {
        var code = (errorCode ?? string.Empty).Trim().ToLowerInvariant();
        var type = (errorType ?? string.Empty).Trim().ToLowerInvariant();
        var msg = (errorMessage ?? string.Empty).Trim().ToLowerInvariant();

        // Never mistake semantic model/auth/quota/encrypted-content errors for gzip rejection.
        if (code is "invalid_encrypted_content" or "context_length_exceeded" or
            "invalid_api_key" or "invalid_token" or "token_expired" or
            "authentication_error" or "permission_error" or "insufficient_quota" or
            "usage_limit_reached" or "model_not_found" or "content_policy_violation" ||
            type is "authentication_error" or "permission_error" ||
            msg.Contains("encrypted content", StringComparison.Ordinal) ||
            msg.Contains("decrypted", StringComparison.Ordinal) ||
            msg.Contains("context_length", StringComparison.Ordinal))
        {
            return false;
        }

        if (msg.Contains("http 415", StringComparison.Ordinal) ||
            msg.Contains("unsupported media type", StringComparison.Ordinal) ||
            msg.Contains("content-encoding", StringComparison.Ordinal) ||
            msg.Contains("decompress", StringComparison.Ordinal) ||
            msg.Contains("gzip", StringComparison.Ordinal) ||
            msg.Contains("invalid json", StringComparison.Ordinal) ||
            code is "invalid_json" or "unsupported_media_type")
        {
            return true;
        }

        // Streaming relays like pool_forward.py collapse upstream 400/415 rejections
        // of compressed bodies into `code=upstream_error, message="CPA upstream HTTP 400"`.
        // Falling back once to identity is safe when zero substantive output was emitted.
        if (code == "upstream_error" &&
            (msg.Contains("http 400", StringComparison.Ordinal) ||
             msg.Contains("http 415", StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    internal static List<byte[]> ExtractSseFrameJsonPayloads(ReadOnlySpan<byte> rawFrame)
    {
        var dataLines = new List<byte[]>(2);
        var remaining = rawFrame;
        while (!remaining.IsEmpty)
        {
            var nl = remaining.IndexOfAny((byte)'\n', (byte)'\r');
            ReadOnlySpan<byte> line;
            if (nl >= 0)
            {
                line = remaining[..nl];
                var step = 1;
                if (remaining[nl] == (byte)'\r' &&
                    nl + 1 < remaining.Length &&
                    remaining[nl + 1] == (byte)'\n')
                {
                    step = 2;
                }
                remaining = remaining[(nl + step)..];
            }
            else
            {
                line = remaining;
                remaining = ReadOnlySpan<byte>.Empty;
            }

            if (!line.StartsWith("data:"u8))
            {
                continue;
            }

            var dataSpan = line["data:".Length..];
            if (!dataSpan.IsEmpty && dataSpan[0] == (byte)' ')
            {
                dataSpan = dataSpan[1..];
            }
            if (dataSpan.IsEmpty || dataSpan.SequenceEqual("[DONE]"u8))
            {
                continue;
            }
            dataLines.Add(dataSpan.ToArray());
        }

        if (dataLines.Count <= 1)
        {
            return dataLines;
        }

        // Per WHATWG SSE spec, multiple `data:` lines within one event block are joined by LF.
        var totalLen = dataLines.Count - 1;
        for (var i = 0; i < dataLines.Count; i++)
        {
            totalLen += dataLines[i].Length;
        }
        var combined = new byte[totalLen];
        var pos = 0;
        for (var i = 0; i < dataLines.Count; i++)
        {
            if (i > 0)
            {
                combined[pos++] = (byte)'\n';
            }
            Buffer.BlockCopy(dataLines[i], 0, combined, pos, dataLines[i].Length);
            pos += dataLines[i].Length;
        }

        try
        {
            using var _ = JsonDocument.Parse(combined);
            return new List<byte[]>(1) { combined };
        }
        catch (JsonException)
        {
            // Non-standard relays sometimes concatenate two frames with single LF;
            // fall back to individual data lines.
            return dataLines;
        }
    }

    internal sealed record CompactionSseAttemptResult(
        bool IsCompleteCompaction,
        bool CanRetry,
        string FailureReason,
        byte[] FilteredStreamBytes,
        bool SawTerminalFailure,
        string? TerminalErrorMessage,
        bool SawSubstantiveNonFailureEvent = false,
        string? ErrorCode = null,
        string? ErrorType = null);

    internal static async Task<CompactionSseAttemptResult> BufferAndValidateCompactionSseAsync(
        Stream upstreamStream,
        TimeSpan idleTimeout,
        TimeSpan attemptTimeout,
        CancellationToken cancellationToken)
    {
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attemptCts.CancelAfter(attemptTimeout);

        var filteredOutput = new MemoryStream(64 * 1024);
        var pending = new List<byte>(8192);
        var buffer = new byte[64 * 1024];
        var sawCompleted = false;
        var hasCompactionOutput = false;
        var sawTerminalFailure = false;
        var sawSubstantiveNonFailureEvent = false;
        var retryableStreamError = false;
        string? terminalErrorMessage = null;
        string? terminalErrorCode = null;
        string? terminalErrorType = null;
        var lastProgressTick = Environment.TickCount64;
        var overflowed = false;
        var prevWasCarriageReturn = false;

        void ProcessFrame(ReadOnlySpan<byte> rawFrame)
        {
            if (rawFrame.IsEmpty || IsKeepAliveSseFrame(rawFrame))
            {
                return;
            }

            Volatile.Write(ref lastProgressTick, Environment.TickCount64);
            var missingTrailingLfCount = rawFrame.Length >= 2 &&
                                         rawFrame[^1] == (byte)'\n' &&
                                         rawFrame[^2] == (byte)'\n'
                ? 0
                : rawFrame[^1] == (byte)'\n' ? 1 : 2;
            if (filteredOutput.Length + rawFrame.Length + missingTrailingLfCount > CompactionSseBufferMaxBytes)
            {
                overflowed = true;
                return;
            }
            filteredOutput.Write(rawFrame);
            for (var pad = 0; pad < missingTrailingLfCount; pad++)
            {
                filteredOutput.WriteByte((byte)'\n');
            }

            var payloads = ExtractSseFrameJsonPayloads(rawFrame);
            foreach (var payloadBytes in payloads)
            {
                try
                {
                    using var doc = JsonDocument.Parse(payloadBytes);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                        ? t.GetString()
                        : null;
                    if (string.Equals(type, "response.output_item.done", StringComparison.Ordinal) ||
                        string.Equals(type, "response.output_item.added", StringComparison.Ordinal))
                    {
                        sawSubstantiveNonFailureEvent = true;
                        if (root.TryGetProperty("item", out var item) &&
                            item.ValueKind == JsonValueKind.Object &&
                            item.TryGetProperty("type", out var itemType) &&
                            itemType.ValueKind == JsonValueKind.String &&
                            string.Equals(itemType.GetString(), "compaction", StringComparison.Ordinal) &&
                            HasNonWhitespaceEncryptedContent(item))
                        {
                            hasCompactionOutput = true;
                        }
                    }
                    else if (string.Equals(type, "response.completed", StringComparison.Ordinal))
                    {
                        sawSubstantiveNonFailureEvent = true;
                        sawCompleted = true;
                        if (root.TryGetProperty("response", out var resp) &&
                            resp.ValueKind == JsonValueKind.Object &&
                            resp.TryGetProperty("output", out var outputArr) &&
                            outputArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var outItem in outputArr.EnumerateArray())
                            {
                                if (outItem.ValueKind == JsonValueKind.Object &&
                                    outItem.TryGetProperty("type", out var outType) &&
                                    outType.ValueKind == JsonValueKind.String &&
                                    string.Equals(outType.GetString(), "compaction", StringComparison.Ordinal) &&
                                    HasNonWhitespaceEncryptedContent(outItem))
                                {
                                    hasCompactionOutput = true;
                                    break;
                                }
                            }
                        }
                    }
                    else if (string.Equals(type, "response.failed", StringComparison.Ordinal) ||
                             string.Equals(type, "error", StringComparison.Ordinal) ||
                             string.Equals(type, "response.incomplete", StringComparison.Ordinal))
                    {
                        sawTerminalFailure = true;
                        var errObj = root.TryGetProperty("error", out var directErr) &&
                                     directErr.ValueKind == JsonValueKind.Object
                            ? directErr
                            : root.TryGetProperty("response", out var failedResp) &&
                              failedResp.ValueKind == JsonValueKind.Object &&
                              failedResp.TryGetProperty("error", out var nestedErr) &&
                              nestedErr.ValueKind == JsonValueKind.Object
                                ? nestedErr
                                : default;
                        var errCode = errObj.ValueKind == JsonValueKind.Object &&
                                      errObj.TryGetProperty("code", out var c) &&
                                      c.ValueKind == JsonValueKind.String
                            ? c.GetString() ?? ""
                            : "";
                        var errType = errObj.ValueKind == JsonValueKind.Object &&
                                      errObj.TryGetProperty("type", out var et) &&
                                      et.ValueKind == JsonValueKind.String
                            ? et.GetString() ?? ""
                            : "";
                        var errMsg = errObj.ValueKind == JsonValueKind.Object &&
                                     errObj.TryGetProperty("message", out var m) &&
                                     m.ValueKind == JsonValueKind.String
                            ? m.GetString()
                            : null;
                        terminalErrorCode = errCode;
                        terminalErrorType = errType;
                        terminalErrorMessage = string.IsNullOrWhiteSpace(errMsg) ? type : errMsg;
                        if (IsRetryablePreOutputSseFailure(errCode, errType, errMsg))
                        {
                            retryableStreamError = true;
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(type))
                    {
                        sawSubstantiveNonFailureEvent = true;
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        bool AppendNormalizedByteAndCheckFrame(byte normalizedLfOrByte)
        {
            pending.Add(normalizedLfOrByte);
            if (pending.Count >= 2 &&
                pending[^1] == (byte)'\n' &&
                pending[^2] == (byte)'\n')
            {
                ProcessFrame(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pending));
                pending.Clear();
                return overflowed;
            }
            return false;
        }

        try
        {
            while (true)
            {
                var elapsedIdleMs = Environment.TickCount64 - Volatile.Read(ref lastProgressTick);
                var remainingIdleMs = (long)idleTimeout.TotalMilliseconds - elapsedIdleMs;
                if (remainingIdleMs <= 0)
                {
                    return new CompactionSseAttemptResult(
                        IsCompleteCompaction: false,
                        CanRetry: true,
                        FailureReason: "stalled_idle",
                        FilteredStreamBytes: Array.Empty<byte>(),
                        SawTerminalFailure: false,
                        TerminalErrorMessage: "上游远程压缩长时间无实质进展，网关已自动中止。",
                        SawSubstantiveNonFailureEvent: sawSubstantiveNonFailureEvent);
                }

                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(attemptCts.Token);
                readCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(50, remainingIdleMs)));

                int read;
                try
                {
                    read = await upstreamStream.ReadAsync(buffer, readCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    var reason = attemptCts.IsCancellationRequested ? "attempt_timeout" : "stalled_idle";
                    return new CompactionSseAttemptResult(
                        IsCompleteCompaction: false,
                        CanRetry: true,
                        FailureReason: reason,
                        FilteredStreamBytes: Array.Empty<byte>(),
                        SawTerminalFailure: false,
                        TerminalErrorMessage: reason == "attempt_timeout"
                            ? "上游远程压缩超过等待上限，网关已自动中止。"
                            : "上游远程压缩长时间无实质进展，网关已自动中止。",
                        SawSubstantiveNonFailureEvent: sawSubstantiveNonFailureEvent);
                }

                if (read == 0)
                {
                    if (prevWasCarriageReturn)
                    {
                        prevWasCarriageReturn = false;
                        if (AppendNormalizedByteAndCheckFrame((byte)'\n'))
                        {
                            return new CompactionSseAttemptResult(
                                IsCompleteCompaction: false,
                                CanRetry: false,
                                FailureReason: "buffer_overflow",
                                FilteredStreamBytes: Array.Empty<byte>(),
                                SawTerminalFailure: true,
                                TerminalErrorMessage: "远程压缩响应体积超出安全缓冲上限。");
                        }
                    }
                    break;
                }

                for (var i = 0; i < read; i++)
                {
                    var b = buffer[i];
                    if (prevWasCarriageReturn)
                    {
                        prevWasCarriageReturn = false;
                        if (b != (byte)'\n' && AppendNormalizedByteAndCheckFrame((byte)'\n'))
                        {
                            return new CompactionSseAttemptResult(
                                IsCompleteCompaction: false,
                                CanRetry: false,
                                FailureReason: "buffer_overflow",
                                FilteredStreamBytes: Array.Empty<byte>(),
                                SawTerminalFailure: true,
                                TerminalErrorMessage: "远程压缩响应体积超出安全缓冲上限。");
                        }
                    }
                    if (b == (byte)'\r')
                    {
                        prevWasCarriageReturn = true;
                        continue;
                    }
                    if (AppendNormalizedByteAndCheckFrame(b))
                    {
                        return new CompactionSseAttemptResult(
                            IsCompleteCompaction: false,
                            CanRetry: false,
                            FailureReason: "buffer_overflow",
                            FilteredStreamBytes: Array.Empty<byte>(),
                            SawTerminalFailure: true,
                            TerminalErrorMessage: "远程压缩响应体积超出安全缓冲上限。");
                    }
                }

                if (pending.Count > CompactionSseBufferMaxBytes)
                {
                    return new CompactionSseAttemptResult(
                        IsCompleteCompaction: false,
                        CanRetry: false,
                        FailureReason: "buffer_overflow",
                        FilteredStreamBytes: Array.Empty<byte>(),
                        SawTerminalFailure: true,
                        TerminalErrorMessage: "远程压缩响应体积超出安全缓冲上限。");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            return new CompactionSseAttemptResult(
                IsCompleteCompaction: false,
                CanRetry: true,
                FailureReason: "transport_disconnected",
                FilteredStreamBytes: Array.Empty<byte>(),
                SawTerminalFailure: false,
                TerminalErrorMessage: "上游远程压缩连接意外中断：" + SanitizeNetworkError(ex.Message),
                SawSubstantiveNonFailureEvent: sawSubstantiveNonFailureEvent);
        }

        if (pending.Count > 0)
        {
            ProcessFrame(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pending));
            pending.Clear();
            if (overflowed)
            {
                return new CompactionSseAttemptResult(
                    IsCompleteCompaction: false,
                    CanRetry: false,
                    FailureReason: "buffer_overflow",
                    FilteredStreamBytes: Array.Empty<byte>(),
                    SawTerminalFailure: true,
                    TerminalErrorMessage: "远程压缩响应体积超出安全缓冲上限。");
            }
        }

        if (sawCompleted && hasCompactionOutput && !sawTerminalFailure)
        {
            return new CompactionSseAttemptResult(
                IsCompleteCompaction: true,
                CanRetry: false,
                FailureReason: "",
                FilteredStreamBytes: filteredOutput.ToArray(),
                SawTerminalFailure: false,
                TerminalErrorMessage: null,
                SawSubstantiveNonFailureEvent: true);
        }

        if (sawTerminalFailure)
        {
            return new CompactionSseAttemptResult(
                IsCompleteCompaction: false,
                CanRetry: retryableStreamError,
                FailureReason: retryableStreamError ? "retryable_stream_error" : "terminal_stream_error",
                FilteredStreamBytes: filteredOutput.ToArray(),
                SawTerminalFailure: true,
                TerminalErrorMessage: terminalErrorMessage,
                SawSubstantiveNonFailureEvent: sawSubstantiveNonFailureEvent,
                ErrorCode: terminalErrorCode,
                ErrorType: terminalErrorType);
        }

        if (!sawCompleted)
        {
            return new CompactionSseAttemptResult(
                IsCompleteCompaction: false,
                CanRetry: true,
                FailureReason: "incomplete_stream",
                FilteredStreamBytes: Array.Empty<byte>(),
                SawTerminalFailure: false,
                TerminalErrorMessage: "上游远程压缩流在 response.completed 之前意外断开。",
                SawSubstantiveNonFailureEvent: sawSubstantiveNonFailureEvent);
        }

        return new CompactionSseAttemptResult(
            IsCompleteCompaction: false,
            CanRetry: true,
            FailureReason: "missing_compaction_output",
            FilteredStreamBytes: filteredOutput.ToArray(),
            SawTerminalFailure: false,
            TerminalErrorMessage: "上游返回了 response.completed，但缺少 compaction 压缩输出项。",
            SawSubstantiveNonFailureEvent: sawSubstantiveNonFailureEvent);
    }

    private static bool IsCompatibleTransientHttpStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private static TimeSpan SelectCompatiblePreOutputRetryDelay(int retryIndex) =>
        retryIndex switch
        {
            <= 0 => TimeSpan.FromMilliseconds(1000),
            1 => TimeSpan.FromMilliseconds(2200),
            _ => TimeSpan.FromMilliseconds(3000)
        };

    internal static bool IsRetryablePreOutputSseFailure(
        string? errorCode,
        string? errorType,
        string? errorMessage)
    {
        var code = (errorCode ?? string.Empty).Trim().ToLowerInvariant();
        var type = (errorType ?? string.Empty).Trim().ToLowerInvariant();
        var message = (errorMessage ?? string.Empty).Trim().ToLowerInvariant();

        // Never replay deterministic client, auth, quota, or payload validation errors.
        if (code is "invalid_request_error" or "invalid_api_key" or "invalid_token" or
                "token_expired" or "authentication_error" or "permission_error" or
                "context_length_exceeded" or "content_policy_violation" or
                "insufficient_quota" or "usage_limit_reached" or "missing_required_parameter" or
                "model_not_found" or "unsupported_value" ||
            type is "invalid_request_error" or "authentication_error" or "permission_error")
        {
            return false;
        }

        if (message.Contains("http 400", StringComparison.Ordinal) ||
            message.Contains("http 401", StringComparison.Ordinal) ||
            message.Contains("http 403", StringComparison.Ordinal) ||
            message.Contains("http 404", StringComparison.Ordinal) ||
            message.Contains("http 413", StringComparison.Ordinal) ||
            message.Contains("http 422", StringComparison.Ordinal))
        {
            return false;
        }

        if (code is "incomplete_stream" or "pool_unavailable" or
            "server_is_overloaded" or "overloaded_error" or
            "service_unavailable_error" or "service_unavailable" or
            "auth_unavailable" or "bad_gateway" or "gateway_timeout" or
            "internal_server_error" or "server_error" or "upstream_timeout")
        {
            return true;
        }

        if (type is "server_error" or "overloaded_error" or "service_unavailable_error")
        {
            return true;
        }

        var hasTransientHttpOrCapacityMessage =
            message.Contains("http 500", StringComparison.Ordinal) ||
            message.Contains("http 502", StringComparison.Ordinal) ||
            message.Contains("http 503", StringComparison.Ordinal) ||
            message.Contains("http 504", StringComparison.Ordinal) ||
            message.Contains("http 520", StringComparison.Ordinal) ||
            message.Contains("http 521", StringComparison.Ordinal) ||
            message.Contains("http 522", StringComparison.Ordinal) ||
            message.Contains("http 523", StringComparison.Ordinal) ||
            message.Contains("http 524", StringComparison.Ordinal) ||
            message.Contains("overloaded", StringComparison.Ordinal) ||
            message.Contains("service unavailable", StringComparison.Ordinal) ||
            message.Contains("temporarily unavailable", StringComparison.Ordinal) ||
            message.Contains("bad gateway", StringComparison.Ordinal) ||
            message.Contains("gateway timeout", StringComparison.Ordinal) ||
            message.Contains("connection reset", StringComparison.Ordinal) ||
            message.Contains("upstream timeout", StringComparison.Ordinal);

        if (code == "upstream_error")
        {
            return string.IsNullOrEmpty(message) || hasTransientHttpOrCapacityMessage;
        }

        return hasTransientHttpOrCapacityMessage;
    }

    internal sealed record CompatibleSsePreludePeekResult(
        bool CanRetryPreOutput,
        string FailureReason,
        string? ErrorMessage,
        byte[] BufferedBytes,
        bool UpstreamReachedEof,
        bool SawTerminalFailure = false,
        string? ErrorCode = null,
        string? ErrorType = null);

    /// <summary>
    /// Peeks the SSE prelude of a compatible API 200 stream before any downstream
    /// headers or bytes are committed. Transparently detects pre-output relay
    /// failures (such as pool_forward.py emitting <c>CPA upstream HTTP 503</c>
    /// inside an HTTP 200 SSE envelope) while passing normal streams through
    /// immediately upon the first substantive frame.
    /// </summary>
    internal static async Task<CompatibleSsePreludePeekResult> PeekCompatibleSsePreludeAsync(
        Stream upstreamStream,
        TimeSpan peekTimeout,
        CancellationToken cancellationToken)
    {
        using var peekCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        peekCts.CancelAfter(peekTimeout);

        var buffered = new MemoryStream(8192);
        var frameBuf = new List<byte>(4096);
        var readBuf = new byte[16 * 1024];
        var sawSubstantiveFrame = false;
        var sawTerminalFailure = false;
        var retryableFailure = false;
        string failureReason = "";
        string? errorMessage = null;
        string? errorCode = null;
        string? errorType = null;

        // Returns true when we have reached a definitive decision and should stop peeking.
        bool InspectCompletedFrame(ReadOnlySpan<byte> rawFrame)
        {
            if (rawFrame.IsEmpty || IsKeepAliveSseFrame(rawFrame))
            {
                return false;
            }

            sawSubstantiveFrame = true;
            var payloads = ExtractSseFrameJsonPayloads(rawFrame);
            foreach (var payloadBytes in payloads)
            {
                try
                {
                    using var doc = JsonDocument.Parse(payloadBytes);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        return true;
                    }
                    var eventType = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                        ? t.GetString() ?? ""
                        : "";
                    if (string.Equals(eventType, "response.failed", StringComparison.Ordinal) ||
                        string.Equals(eventType, "error", StringComparison.Ordinal))
                    {
                        sawTerminalFailure = true;
                        var errObj = root.TryGetProperty("error", out var directErr) &&
                                     directErr.ValueKind == JsonValueKind.Object
                            ? directErr
                            : root.TryGetProperty("response", out var failedResp) &&
                              failedResp.ValueKind == JsonValueKind.Object &&
                              failedResp.TryGetProperty("error", out var nestedErr) &&
                              nestedErr.ValueKind == JsonValueKind.Object
                                ? nestedErr
                                : default;
                        var errCode = errObj.ValueKind == JsonValueKind.Object &&
                                      errObj.TryGetProperty("code", out var c) &&
                                      c.ValueKind == JsonValueKind.String
                            ? c.GetString()
                            : null;
                        var errType = errObj.ValueKind == JsonValueKind.Object &&
                                      errObj.TryGetProperty("type", out var et) &&
                                      et.ValueKind == JsonValueKind.String
                            ? et.GetString()
                            : null;
                        var errMsg = errObj.ValueKind == JsonValueKind.Object &&
                                     errObj.TryGetProperty("message", out var m) &&
                                     m.ValueKind == JsonValueKind.String
                            ? m.GetString()
                            : null;
                        errorCode = errCode;
                        errorType = errType;
                        errorMessage = errMsg;
                        if (IsRetryablePreOutputSseFailure(errCode, errType, errMsg))
                        {
                            retryableFailure = true;
                            failureReason = "sse_preoutput_transient_error";
                        }
                    }
                    // Either retryable pre-output failure or normal first substantive event
                    // (e.g. response.created) — stop peeking immediately.
                    return true;
                }
                catch (JsonException)
                {
                    return true;
                }
            }

            return true;
        }

        try
        {
            while (true)
            {
                int read;
                try
                {
                    read = await upstreamStream.ReadAsync(readBuf, peekCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Peek budget expired without a substantive event; pass through immediately
                    // so slow-TTFB upstream streams are never delayed further.
                    return new CompatibleSsePreludePeekResult(
                        CanRetryPreOutput: false,
                        FailureReason: "",
                        ErrorMessage: null,
                        BufferedBytes: buffered.ToArray(),
                        UpstreamReachedEof: false);
                }

                if (read == 0)
                {
                    if (frameBuf.Count > 0)
                    {
                        InspectCompletedFrame(
                            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(frameBuf));
                        frameBuf.Clear();
                    }

                    if (!sawSubstantiveFrame)
                    {
                        return new CompatibleSsePreludePeekResult(
                            CanRetryPreOutput: true,
                            FailureReason: "sse_preoutput_empty_eof",
                            ErrorMessage: "上游流在产生任何实质事件前断开。",
                            BufferedBytes: buffered.ToArray(),
                            UpstreamReachedEof: true);
                    }

                    return new CompatibleSsePreludePeekResult(
                        CanRetryPreOutput: retryableFailure,
                        FailureReason: failureReason,
                        ErrorMessage: errorMessage,
                        BufferedBytes: buffered.ToArray(),
                        UpstreamReachedEof: true,
                        SawTerminalFailure: sawTerminalFailure,
                        ErrorCode: errorCode,
                        ErrorType: errorType);
                }

                buffered.Write(readBuf, 0, read);

                var decided = false;
                for (var i = 0; i < read; i++)
                {
                    var b = readBuf[i];
                    frameBuf.Add(b);
                    if (EndsWithSseFrameBoundary(frameBuf))
                    {
                        if (InspectCompletedFrame(
                                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(frameBuf)))
                        {
                            decided = true;
                            break;
                        }
                        frameBuf.Clear();
                    }
                }

                if (decided)
                {
                    return new CompatibleSsePreludePeekResult(
                        CanRetryPreOutput: retryableFailure,
                        FailureReason: failureReason,
                        ErrorMessage: errorMessage,
                        BufferedBytes: buffered.ToArray(),
                        UpstreamReachedEof: false,
                        SawTerminalFailure: sawTerminalFailure,
                        ErrorCode: errorCode,
                        ErrorType: errorType);
                }

                if (buffered.Length >= CompatibleSsePreludeMaxBytes)
                {
                    return new CompatibleSsePreludePeekResult(
                        CanRetryPreOutput: false,
                        FailureReason: "",
                        ErrorMessage: null,
                        BufferedBytes: buffered.ToArray(),
                        UpstreamReachedEof: false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            if (!sawSubstantiveFrame)
            {
                return new CompatibleSsePreludePeekResult(
                    CanRetryPreOutput: true,
                    FailureReason: "sse_preoutput_disconnected",
                    ErrorMessage: SanitizeNetworkError(ex.Message),
                    BufferedBytes: buffered.ToArray(),
                    UpstreamReachedEof: true);
            }

            return new CompatibleSsePreludePeekResult(
                CanRetryPreOutput: retryableFailure,
                FailureReason: failureReason,
                ErrorMessage: errorMessage,
                BufferedBytes: buffered.ToArray(),
                UpstreamReachedEof: true,
                SawTerminalFailure: sawTerminalFailure,
                ErrorCode: errorCode,
                ErrorType: errorType);
        }
    }

    private sealed class SseSubstantiveProgressTracker
    {
        private readonly List<byte> _frame = new(1024);
        private long _lastProgressTick = Environment.TickCount64;
        private bool _prevWasCr;

        internal long LastProgressTick => Volatile.Read(ref _lastProgressTick);

        private void AppendNormalized(byte b)
        {
            if (_frame.Count < 64 * 1024)
            {
                _frame.Add(b);
            }
            if (_frame.Count >= 2 &&
                _frame[^1] == (byte)'\n' &&
                _frame[^2] == (byte)'\n')
            {
                if (FrameHasSubstantiveProgress(
                        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_frame)))
                {
                    Volatile.Write(ref _lastProgressTick, Environment.TickCount64);
                }
                _frame.Clear();
            }
            else if (_frame.Count >= 64 * 1024)
            {
                Volatile.Write(ref _lastProgressTick, Environment.TickCount64);
                _frame.Clear();
            }
        }

        internal void Observe(ReadOnlySpan<byte> chunk)
        {
            for (var i = 0; i < chunk.Length; i++)
            {
                var b = chunk[i];
                if (_prevWasCr)
                {
                    _prevWasCr = false;
                    if (b != (byte)'\n')
                    {
                        AppendNormalized((byte)'\n');
                    }
                }
                if (b == (byte)'\r')
                {
                    _prevWasCr = true;
                    continue;
                }
                AppendNormalized(b);
            }
        }
    }

    private static void ValidateCompactionAndSearchSelfTest()
    {
        // 1. Compatible API URI allowlist must admit /alpha/search while still rejecting extra paths & traversal.
        var searchUriOk = TryBuildCompatibleApiUpstreamUri(
            new Uri("https://api.example.invalid/v1"),
            new Uri(LocalPatGateway.ListenerPrefix + "backend-api/codex/alpha/search"),
            out var searchUpstream);
        var searchExtraRejected = !TryBuildCompatibleApiUpstreamUri(
            new Uri("https://api.example.invalid/v1"),
            new Uri(LocalPatGateway.ListenerPrefix + "backend-api/codex/alpha/search/extra"),
            out _);
        if (!searchUriOk ||
            searchUpstream.AbsoluteUri != "https://api.example.invalid/v1/alpha/search" ||
            !searchExtraRejected ||
            !IsCompatibleSearchRequest(new Uri(LocalPatGateway.ListenerPrefix + "backend-api/codex/alpha/search")) ||
            IsCompatibleSearchRequest(new Uri(LocalPatGateway.ListenerPrefix + "backend-api/codex/responses")))
        {
            throw new InvalidOperationException(
                "Compatible API gateway URI allowlist failed /alpha/search validation.");
        }

        // 2. Search body rewrite preserves non-model fields and normalizes missing/disallowed models safely.
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "gpt-6.2-astra", "gpt-6.1-sol" };
        var searchWithMissingModel = RewriteCompatibleApiSearchRequestBody(
            Encoding.UTF8.GetBytes("{\"id\":\"s1\",\"queries\":[\"codex\"]}"),
            "gpt-6.2-astra",
            allowed);
        using var searchDoc1 = JsonDocument.Parse(searchWithMissingModel);
        var searchWithUnknownModel = RewriteCompatibleApiSearchRequestBody(
            Encoding.UTF8.GetBytes("{\"id\":\"s2\",\"model\":\"gpt-unknown\",\"queries\":[\"codex\"]}"),
            "gpt-6.2-astra",
            allowed);
        using var searchDoc2 = JsonDocument.Parse(searchWithUnknownModel);
        var searchWithAllowedModel = RewriteCompatibleApiSearchRequestBody(
            Encoding.UTF8.GetBytes("{\"id\":\"s3\",\"model\":\"gpt-6.1-sol\",\"queries\":[\"codex\"]}"),
            "gpt-6.2-astra",
            allowed);
        using var searchDoc3 = JsonDocument.Parse(searchWithAllowedModel);
        if (searchDoc1.RootElement.GetProperty("model").GetString() != "gpt-6.2-astra" ||
            searchDoc1.RootElement.GetProperty("id").GetString() != "s1" ||
            searchDoc2.RootElement.GetProperty("model").GetString() != "gpt-6.2-astra" ||
            searchDoc3.RootElement.GetProperty("model").GetString() != "gpt-6.1-sol")
        {
            throw new InvalidOperationException(
                "Compatible API /alpha/search request body rewrite failed.");
        }

        // 3. Search unsupported detection: 404/405/501 fallback, but OpenAI param-validation 400 must NOT fallback.
        using var search404 = new HttpResponseMessage(HttpStatusCode.NotFound);
        using var search400Param = new HttpResponseMessage(HttpStatusCode.BadRequest);
        using var search400Unsupported = new HttpResponseMessage(HttpStatusCode.BadRequest);
        if (!IsCompatibleSearchUnsupportedResponse(search404, "{\"detail\":\"Not Found\"}"u8) ||
            IsCompatibleSearchUnsupportedResponse(
                search400Param,
                "{\"error\":{\"code\":\"missing_required_parameter\",\"param\":\"id\"}}"u8) ||
            !IsCompatibleSearchUnsupportedResponse(
                search400Unsupported,
                "{\"error\":{\"message\":\"unsupported endpoint\"}}"u8))
        {
            throw new InvalidOperationException(
                "Compatible API /alpha/search unsupported-response classifier failed.");
        }

        // 4. Remote compaction v2 detector: recognizes trailing compaction_trigger stream=true, ignores normal turns.
        var responsesUri = new Uri(LocalPatGateway.ListenerPrefix + "backend-api/codex/responses");
        var compactBody = Encoding.UTF8.GetBytes(
            "{\"model\":\"gpt-6-astra\",\"stream\":true,\"input\":[{\"role\":\"user\",\"content\":\"hi\"},{\"type\":\"compaction_trigger\"}]}");
        var normalBody = Encoding.UTF8.GetBytes(
            "{\"model\":\"gpt-6-astra\",\"stream\":true,\"input\":[{\"role\":\"user\",\"content\":\"mention compaction_trigger in text\"}]}");
        var nonStreamCompactBody = Encoding.UTF8.GetBytes(
            "{\"model\":\"gpt-6-astra\",\"stream\":false,\"input\":[{\"type\":\"compaction_trigger\"}]}");
        if (!IsRemoteCompactionV2Request(responsesUri, compactBody) ||
            IsRemoteCompactionV2Request(responsesUri, normalBody) ||
            IsRemoteCompactionV2Request(responsesUri, nonStreamCompactBody))
        {
            throw new InvalidOperationException(
                "Remote compaction v2 detector misclassified request payload.");
        }

        // 5. Keepalive frame classification and compaction SSE buffer/filter validation.
        if (!IsKeepAliveSseFrame(": pool keep-alive\n\n"u8) ||
            !IsKeepAliveSseFrame("event: keepalive\ndata: {\"type\":\"keepalive\"}\n\n"u8) ||
            IsKeepAliveSseFrame("event: response.completed\ndata: {\"type\":\"response.completed\"}\n\n"u8))
        {
            throw new InvalidOperationException("SSE keepalive frame classifier failed.");
        }

        var validSse =
            ": pool keep-alive\n\n" +
            "event: keepalive\ndata: {\"type\":\"keepalive\"}\n\n" +
            "event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_cmp_1\"}}\n\n" +
            "event: response.output_item.done\ndata: {\"type\":\"response.output_item.done\",\"item\":{\"type\":\"compaction\",\"encrypted_content\":\"enc_abc\"}}\n\n" +
            "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_cmp_1\",\"output\":[{\"type\":\"compaction\",\"encrypted_content\":\"enc_abc\"}]}}\n\n";
        using var validStream = new MemoryStream(Encoding.UTF8.GetBytes(validSse));
        var okResult = BufferAndValidateCompactionSseAsync(
            validStream,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            CancellationToken.None).GetAwaiter().GetResult();
        var filteredText = Encoding.UTF8.GetString(okResult.FilteredStreamBytes);
        if (!okResult.IsCompleteCompaction ||
            okResult.CanRetry ||
            filteredText.Contains("keepalive", StringComparison.OrdinalIgnoreCase) ||
            filteredText.Contains("pool keep-alive", StringComparison.OrdinalIgnoreCase) ||
            !filteredText.Contains("response.completed", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Compaction SSE buffer failed to accept valid compaction or strip keepalive noise.");
        }

        var truncatedSse =
            "event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_cmp_2\"}}\n\n" +
            "event: keepalive\ndata: {\"type\":\"keepalive\"}\n\n";
        using var truncatedStream = new MemoryStream(Encoding.UTF8.GetBytes(truncatedSse));
        var truncatedResult = BufferAndValidateCompactionSseAsync(
            truncatedStream,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            CancellationToken.None).GetAwaiter().GetResult();
        if (truncatedResult.IsCompleteCompaction ||
            !truncatedResult.CanRetry ||
            truncatedResult.FailureReason != "incomplete_stream")
        {
            throw new InvalidOperationException(
                "Truncated compaction stream must be marked retryable incomplete_stream.");
        }

        // 6. Large compatible API payload (>= 1 MiB) auto-compresses to gzip.
        var largeCompatiblePayload = Encoding.UTF8.GetBytes(
            "{\"model\":\"gpt-test\",\"input\":\"" + new string('z', CompatibleApiAutoCompressMinBytes + 1024) + "\"}");
        var largeCompatibleAutoGzip = SelectOutboundRequestBody(
            largeCompatiblePayload,
            new ReplayableModelRequestBody(largeCompatiblePayload),
            isModelRequest: true,
            isCompatibleApi: true,
            bodyContentModified: true,
            encodingOverride: null);
        if (largeCompatibleAutoGzip.ContentEncoding != "gzip" ||
            !largeCompatibleAutoGzip.WasAutoCompressed ||
            largeCompatibleAutoGzip.Body == null ||
            largeCompatibleAutoGzip.Body.Length >= largeCompatiblePayload.Length)
        {
            throw new InvalidOperationException(
                "Large compatible API payload (>= 1 MiB) must auto-compress to gzip.");
        }

        // 7. Continuous keepalive-only SSE stream must trigger stalled_idle instead of hanging forever.
        using var stalledStream = new EndlessKeepAliveTestStream();
        var stalledResult = BufferAndValidateCompactionSseAsync(
            stalledStream,
            idleTimeout: TimeSpan.FromMilliseconds(180),
            attemptTimeout: TimeSpan.FromSeconds(5),
            CancellationToken.None).GetAwaiter().GetResult();
        if (stalledResult.IsCompleteCompaction ||
            !stalledResult.CanRetry ||
            stalledResult.FailureReason != "stalled_idle")
        {
            throw new InvalidOperationException(
                "Keepalive-only compaction stream must abort as retryable stalled_idle.");
        }

        // 8. Pre-output transient SSE failure classification (e.g. CPA upstream HTTP 503 vs HTTP 400).
        if (!IsRetryablePreOutputSseFailure("upstream_error", null, "CPA upstream HTTP 503") ||
            !IsRetryablePreOutputSseFailure("upstream_error", null, "CPA upstream HTTP 502") ||
            !IsRetryablePreOutputSseFailure("upstream_error", null, "CPA upstream HTTP 504") ||
            !IsRetryablePreOutputSseFailure("server_is_overloaded", null, "overloaded") ||
            IsRetryablePreOutputSseFailure("upstream_error", null, "CPA upstream HTTP 400") ||
            IsRetryablePreOutputSseFailure("invalid_request_error", null, "bad parameter") ||
            IsRetryablePreOutputSseFailure("authentication_error", null, "invalid key") ||
            IsRetryablePreOutputSseFailure("insufficient_quota", null, "quota exceeded"))
        {
            throw new InvalidOperationException(
                "Pre-output SSE transient failure classifier misclassified error.");
        }

        // 9. Pre-output SSE prelude peeker detects CPA 503 / empty EOF and passes normal streams cleanly.
        var cpa503Sse =
            ": pool keep-alive\n\n" +
            "event: response.failed\n" +
            "data: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":{\"code\":\"upstream_error\",\"message\":\"CPA upstream HTTP 503\"}}}\n\n";
        using var cpa503Stream = new MemoryStream(Encoding.UTF8.GetBytes(cpa503Sse));
        var cpa503Peek = PeekCompatibleSsePreludeAsync(
            cpa503Stream,
            TimeSpan.FromSeconds(5),
            CancellationToken.None).GetAwaiter().GetResult();
        if (!cpa503Peek.CanRetryPreOutput ||
            cpa503Peek.FailureReason != "sse_preoutput_transient_error")
        {
            throw new InvalidOperationException(
                "SSE prelude peeker failed to mark CPA upstream HTTP 503 as retryable pre-output failure.");
        }

        var normalSse =
            ": pool keep-alive\n\n" +
            "event: response.created\n" +
            "data: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_ok_1\"}}\n\n" +
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_ok_1\"}}\n\n";
        using var normalSseStream = new MemoryStream(Encoding.UTF8.GetBytes(normalSse));
        var normalPeek = PeekCompatibleSsePreludeAsync(
            normalSseStream,
            TimeSpan.FromSeconds(5),
            CancellationToken.None).GetAwaiter().GetResult();
        var normalRest = new MemoryStream();
        normalRest.Write(normalPeek.BufferedBytes);
        normalSseStream.CopyTo(normalRest);
        if (normalPeek.CanRetryPreOutput ||
            Encoding.UTF8.GetString(normalRest.ToArray()) != normalSse)
        {
            throw new InvalidOperationException(
                "SSE prelude peeker must pass normal streams through with zero byte loss.");
        }

        var emptyKeepAliveSse = ": pool keep-alive\n\n";
        using var emptyKeepAliveStream = new MemoryStream(Encoding.UTF8.GetBytes(emptyKeepAliveSse));
        var emptyPeek = PeekCompatibleSsePreludeAsync(
            emptyKeepAliveStream,
            TimeSpan.FromSeconds(5),
            CancellationToken.None).GetAwaiter().GetResult();
        if (!emptyPeek.CanRetryPreOutput ||
            emptyPeek.FailureReason != "sse_preoutput_empty_eof")
        {
            throw new InvalidOperationException(
                "SSE prelude peeker must mark keepalive-only EOF as retryable pre-output empty EOF.");
        }

        var clientErrorSse =
            "event: response.failed\n" +
            "data: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":{\"code\":\"upstream_error\",\"message\":\"CPA upstream HTTP 400\"}}}\n\n";
        using var clientErrorStream = new MemoryStream(Encoding.UTF8.GetBytes(clientErrorSse));
        var clientErrorPeek = PeekCompatibleSsePreludeAsync(
            clientErrorStream,
            TimeSpan.FromSeconds(5),
            CancellationToken.None).GetAwaiter().GetResult();
        if (clientErrorPeek.CanRetryPreOutput || !clientErrorPeek.SawTerminalFailure)
        {
            throw new InvalidOperationException(
                "SSE prelude peeker must NOT retry deterministic client errors such as HTTP 400.");
        }

        // 10. Mixed LF/CRLF ("\n\r\n") framing, multiline data: JSON, trailing EOF LF padding,
        // empty encrypted_content rejection, and auto-compressed SSE 400/415 fallback detection.
        var mixedBoundary503 =
            "event: response.failed\n" +
            "data: {\"type\":\"response.failed\",\n" +
            "data: \"response\":{\"status\":\"failed\",\"error\":{\"code\":\"upstream_error\",\"message\":\"CPA upstream HTTP 503\"}}}\n\r\n";
        using var mixedStream = new MemoryStream(Encoding.UTF8.GetBytes(mixedBoundary503));
        var mixedPeek = PeekCompatibleSsePreludeAsync(
            mixedStream,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None).GetAwaiter().GetResult();
        if (!mixedPeek.CanRetryPreOutput || mixedPeek.ErrorCode != "upstream_error")
        {
            throw new InvalidOperationException(
                "Mixed LF/CRLF boundary or multiline data: SSE failed to trigger pre-output retry.");
        }

        var singleLfEofCompact =
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"r1\",\"output\":[{\"type\":\"compaction\",\"encrypted_content\":\"enc_valid\"}]}}\n";
        using var singleLfStream = new MemoryStream(Encoding.UTF8.GetBytes(singleLfEofCompact));
        var singleLfResult = BufferAndValidateCompactionSseAsync(
            singleLfStream,
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(5),
            CancellationToken.None).GetAwaiter().GetResult();
        if (!singleLfResult.IsCompleteCompaction ||
            !Encoding.UTF8.GetString(singleLfResult.FilteredStreamBytes).EndsWith("\n\n", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Compaction tail frame missing trailing blank line must be padded to valid SSE '\\n\\n'.");
        }

        var emptyEncCompact =
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"r2\",\"output\":[{\"type\":\"compaction\",\"encrypted_content\":\"   \"}]}}\n\n";
        using var emptyEncStream = new MemoryStream(Encoding.UTF8.GetBytes(emptyEncCompact));
        var emptyEncResult = BufferAndValidateCompactionSseAsync(
            emptyEncStream,
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(5),
            CancellationToken.None).GetAwaiter().GetResult();
        if (emptyEncResult.IsCompleteCompaction ||
            !emptyEncResult.CanRetry ||
            emptyEncResult.FailureReason != "missing_compaction_output")
        {
            throw new InvalidOperationException(
                "Compaction output with empty encrypted_content must be rejected as missing_compaction_output.");
        }

        if (!IsAutoCompressRejectedSseFailure("upstream_error", null, "CPA upstream HTTP 400") ||
            !IsAutoCompressRejectedSseFailure("upstream_error", null, "CPA upstream HTTP 415") ||
            IsAutoCompressRejectedSseFailure("invalid_encrypted_content", "invalid_request_error", "Encrypted content could not be decrypted") ||
            IsAutoCompressRejectedSseFailure("context_length_exceeded", null, "HTTP 400 context_length_exceeded"))
        {
            throw new InvalidOperationException(
                "Auto-compress SSE fallback classifier misclassified rejection.");
        }
    }

    private sealed class EndlessKeepAliveTestStream : Stream
    {
        private static readonly byte[] Frame =
            Encoding.UTF8.GetBytes("event: keepalive\ndata: {\"type\":\"keepalive\"}\n\n");

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(40, cancellationToken);
            var n = Math.Min(buffer.Length, Frame.Length);
            Frame.AsMemory(0, n).CopyTo(buffer);
            return n;
        }
    }
}
