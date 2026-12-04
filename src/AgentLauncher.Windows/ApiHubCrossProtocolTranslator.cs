using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentLauncher.Windows;

internal static class ApiHubCrossProtocolTranslator
{
    public static byte[] TranslateAnthropicToOpenAiRequest(JsonDocument anthropicDoc, string targetModel)
    {
        var root = anthropicDoc.RootElement;
        using var buffer = new MemoryStream();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("model", targetModel);

        // Messages array (with optional system prompt prepended)
        writer.WritePropertyName("messages");
        writer.WriteStartArray();

        if (root.TryGetProperty("system", out var systemProp))
        {
            var systemText = ExtractTextFromContent(systemProp);
            if (!string.IsNullOrEmpty(systemText))
            {
                writer.WriteStartObject();
                writer.WriteString("role", "system");
                writer.WriteString("content", systemText);
                writer.WriteEndObject();
            }
        }

        if (root.TryGetProperty("messages", out var messagesProp) && messagesProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var msg in messagesProp.EnumerateArray())
            {
                if (msg.ValueKind != JsonValueKind.Object) continue;
                var role = msg.TryGetProperty("role", out var roleProp) && roleProp.ValueKind == JsonValueKind.String
                    ? roleProp.GetString() ?? "user"
                    : "user";
                if (!msg.TryGetProperty("content", out var contentProp)) continue;

                if (contentProp.ValueKind == JsonValueKind.String)
                {
                    writer.WriteStartObject();
                    writer.WriteString("role", role);
                    writer.WriteString("content", contentProp.GetString());
                    writer.WriteEndObject();
                }
                else if (contentProp.ValueKind == JsonValueKind.Array)
                {
                    if (role == "assistant")
                    {
                        WriteAssistantBlocks(writer, contentProp);
                    }
                    else
                    {
                        WriteUserBlocks(writer, role, contentProp);
                    }
                }
            }
        }

        writer.WriteEndArray();

        if (root.TryGetProperty("max_tokens", out var maxTokens) && maxTokens.ValueKind == JsonValueKind.Number)
        {
            writer.WritePropertyName("max_tokens");
            maxTokens.WriteTo(writer);
        }

        if (root.TryGetProperty("temperature", out var temperature) && temperature.ValueKind == JsonValueKind.Number)
        {
            writer.WritePropertyName("temperature");
            temperature.WriteTo(writer);
        }

        if (root.TryGetProperty("top_p", out var topP) && topP.ValueKind == JsonValueKind.Number)
        {
            writer.WritePropertyName("top_p");
            topP.WriteTo(writer);
        }

        if (root.TryGetProperty("stream", out var streamProp) && streamProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            writer.WriteBoolean("stream", streamProp.GetBoolean());
            if (streamProp.GetBoolean())
            {
                writer.WritePropertyName("stream_options");
                writer.WriteStartObject();
                writer.WriteBoolean("include_usage", true);
                writer.WriteEndObject();
            }
        }

        if (root.TryGetProperty("stop_sequences", out var stopSeq) && stopSeq.ValueKind == JsonValueKind.Array)
        {
            writer.WritePropertyName("stop");
            stopSeq.WriteTo(writer);
        }

        if (root.TryGetProperty("tools", out var toolsProp) && toolsProp.ValueKind == JsonValueKind.Array && toolsProp.GetArrayLength() > 0)
        {
            writer.WritePropertyName("tools");
            writer.WriteStartArray();
            foreach (var tool in toolsProp.EnumerateArray())
            {
                if (tool.ValueKind != JsonValueKind.Object) continue;
                if (!tool.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String) continue;

                writer.WriteStartObject();
                writer.WriteString("type", "function");
                writer.WritePropertyName("function");
                writer.WriteStartObject();
                writer.WriteString("name", nameProp.GetString());
                if (tool.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String)
                {
                    writer.WriteString("description", descProp.GetString());
                }
                if (tool.TryGetProperty("input_schema", out var schemaProp) && schemaProp.ValueKind == JsonValueKind.Object)
                {
                    writer.WritePropertyName("parameters");
                    schemaProp.WriteTo(writer);
                }
                else
                {
                    writer.WritePropertyName("parameters");
                    writer.WriteStartObject();
                    writer.WriteString("type", "object");
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        if (root.TryGetProperty("tool_choice", out var toolChoiceProp) && toolChoiceProp.ValueKind == JsonValueKind.Object)
        {
            if (toolChoiceProp.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
            {
                switch (typeProp.GetString())
                {
                    case "auto":
                        writer.WriteString("tool_choice", "auto");
                        break;
                    case "any":
                        writer.WriteString("tool_choice", "required");
                        break;
                    case "none":
                        writer.WriteString("tool_choice", "none");
                        break;
                    case "tool":
                        if (toolChoiceProp.TryGetProperty("name", out var tcName) && tcName.ValueKind == JsonValueKind.String)
                        {
                            writer.WritePropertyName("tool_choice");
                            writer.WriteStartObject();
                            writer.WriteString("type", "function");
                            writer.WritePropertyName("function");
                            writer.WriteStartObject();
                            writer.WriteString("name", tcName.GetString());
                            writer.WriteEndObject();
                            writer.WriteEndObject();
                        }
                        break;
                }
            }
        }

        writer.WriteEndObject();
        writer.Flush();
        return buffer.ToArray();
    }

    private static void WriteAssistantBlocks(Utf8JsonWriter writer, JsonElement blocks)
    {
        var textBuilder = new StringBuilder();
        var toolCalls = new List<JsonElement>();

        foreach (var block in blocks.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            var type = block.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (type == "text" && block.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
            {
                textBuilder.Append(textProp.GetString());
            }
            else if (type == "tool_use")
            {
                toolCalls.Add(block);
            }
        }

        writer.WriteStartObject();
        writer.WriteString("role", "assistant");
        if (textBuilder.Length > 0)
        {
            writer.WriteString("content", textBuilder.ToString());
        }
        else if (toolCalls.Count == 0)
        {
            writer.WriteString("content", "");
        }
        else
        {
            writer.WriteNull("content");
        }

        if (toolCalls.Count > 0)
        {
            writer.WritePropertyName("tool_calls");
            writer.WriteStartArray();
            foreach (var tc in toolCalls)
            {
                var id = tc.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String ? idProp.GetString() ?? "" : "";
                var name = tc.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String ? nameProp.GetString() ?? "" : "";
                var args = tc.TryGetProperty("input", out var inputProp) ? inputProp.GetRawText() : "{}";

                writer.WriteStartObject();
                writer.WriteString("id", id);
                writer.WriteString("type", "function");
                writer.WritePropertyName("function");
                writer.WriteStartObject();
                writer.WriteString("name", name);
                writer.WriteString("arguments", args);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static void WriteUserBlocks(Utf8JsonWriter writer, string role, JsonElement blocks)
    {
        var nonToolBlocks = new List<JsonElement>();
        var hasImages = false;

        foreach (var block in blocks.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            var type = block.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (type == "tool_result")
            {
                var toolUseId = block.TryGetProperty("tool_use_id", out var idProp) && idProp.ValueKind == JsonValueKind.String ? idProp.GetString() ?? "" : "";
                var resultText = block.TryGetProperty("content", out var contentProp) ? ExtractTextFromContent(contentProp) : "";
                writer.WriteStartObject();
                writer.WriteString("role", "tool");
                writer.WriteString("tool_call_id", toolUseId);
                writer.WriteString("content", resultText);
                writer.WriteEndObject();
            }
            else
            {
                if (type == "image") hasImages = true;
                nonToolBlocks.Add(block);
            }
        }

        if (nonToolBlocks.Count == 0) return;

        writer.WriteStartObject();
        writer.WriteString("role", role);
        if (!hasImages)
        {
            var sb = new StringBuilder();
            foreach (var b in nonToolBlocks)
            {
                if (b.TryGetProperty("type", out var t) && t.GetString() == "text" && b.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                {
                    sb.Append(txt.GetString());
                }
            }
            writer.WriteString("content", sb.ToString());
        }
        else
        {
            writer.WritePropertyName("content");
            writer.WriteStartArray();
            foreach (var b in nonToolBlocks)
            {
                var type = b.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                if (type == "text" && b.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", txt.GetString());
                    writer.WriteEndObject();
                }
                else if (type == "image" && b.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.Object)
                {
                    var srcType = src.TryGetProperty("type", out var st) ? st.GetString() : null;
                    if (srcType == "base64" && src.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.String)
                    {
                        var mediaType = src.TryGetProperty("media_type", out var mt) && mt.ValueKind == JsonValueKind.String ? mt.GetString() : "image/png";
                        writer.WriteStartObject();
                        writer.WriteString("type", "image_url");
                        writer.WritePropertyName("image_url");
                        writer.WriteStartObject();
                        writer.WriteString("url", $"data:{mediaType};base64,{dataProp.GetString()}");
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }
                }
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static string ExtractTextFromContent(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String) return element.GetString() ?? "";
        if (element.ValueKind != JsonValueKind.Array) return "";
        var sb = new StringBuilder();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String && typeProp.GetString() == "text" &&
                item.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(textProp.GetString());
            }
        }
        return sb.ToString();
    }

    public static byte[] TranslateOpenAiToAnthropicResponse(
        byte[] openAiJsonBytes,
        string modelAlias,
        out long? inputTokens,
        out long? outputTokens)
    {
        using var doc = JsonDocument.Parse(openAiJsonBytes, new JsonDocumentOptions { MaxDepth = 64 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Expected JSON object.");

        var rawId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
            ? idProp.GetString()
            : null;
        var msgId = !string.IsNullOrEmpty(rawId) && rawId.StartsWith("msg_", StringComparison.Ordinal)
            ? rawId
            : "msg_" + (string.IsNullOrEmpty(rawId) ? Guid.NewGuid().ToString("N") : rawId);

        inputTokens = null;
        outputTokens = null;
        if (root.TryGetProperty("usage", out var usageProp) && usageProp.ValueKind == JsonValueKind.Object)
        {
            if (usageProp.TryGetProperty("prompt_tokens", out var pt) && pt.ValueKind == JsonValueKind.Number && pt.TryGetInt64(out var ptv))
                inputTokens = ptv;
            if (usageProp.TryGetProperty("completion_tokens", out var ct) && ct.ValueKind == JsonValueKind.Number && ct.TryGetInt64(out var ctv))
                outputTokens = ctv;
        }

        string? contentText = null;
        string? finishReason = null;
        var toolCalls = new List<(string Id, string Name, string Arguments)>();

        if (root.TryGetProperty("choices", out var choicesProp) && choicesProp.ValueKind == JsonValueKind.Array && choicesProp.GetArrayLength() > 0)
        {
            var firstChoice = choicesProp[0];
            if (firstChoice.TryGetProperty("finish_reason", out var frProp) && frProp.ValueKind == JsonValueKind.String)
                finishReason = frProp.GetString();

            if (firstChoice.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.Object)
            {
                if (msgProp.TryGetProperty("content", out var cp) && cp.ValueKind == JsonValueKind.String)
                    contentText = cp.GetString();

                if (msgProp.TryGetProperty("tool_calls", out var tcProp) && tcProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in tcProp.EnumerateArray())
                    {
                        if (tc.ValueKind != JsonValueKind.Object) continue;
                        var tcId = tc.TryGetProperty("id", out var tcIdProp) && tcIdProp.ValueKind == JsonValueKind.String
                            ? tcIdProp.GetString() ?? ("toolu_" + Guid.NewGuid().ToString("N")[..12])
                            : "toolu_" + Guid.NewGuid().ToString("N")[..12];
                        if (tc.TryGetProperty("function", out var fnProp) && fnProp.ValueKind == JsonValueKind.Object)
                        {
                            var fnName = fnProp.TryGetProperty("name", out var fnNameProp) && fnNameProp.ValueKind == JsonValueKind.String
                                ? fnNameProp.GetString() ?? ""
                                : "";
                            var fnArgs = fnProp.TryGetProperty("arguments", out var fnArgsProp) && fnArgsProp.ValueKind == JsonValueKind.String
                                ? fnArgsProp.GetString() ?? "{}"
                                : "{}";
                            toolCalls.Add((tcId, fnName, fnArgs));
                        }
                    }
                }
            }
        }

        var stopReason = MapStopReason(finishReason, toolCalls.Count > 0);

        using var buffer = new MemoryStream();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("id", msgId);
        writer.WriteString("type", "message");
        writer.WriteString("role", "assistant");
        writer.WriteString("model", modelAlias);

        writer.WritePropertyName("content");
        writer.WriteStartArray();
        if (!string.IsNullOrEmpty(contentText) || toolCalls.Count == 0)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "text");
            writer.WriteString("text", contentText ?? "");
            writer.WriteEndObject();
        }
        foreach (var (tcId, fnName, fnArgs) in toolCalls)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "tool_use");
            writer.WriteString("id", tcId);
            writer.WriteString("name", fnName);
            writer.WritePropertyName("input");
            WriteRawJsonOrEmptyObject(writer, fnArgs);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WriteString("stop_reason", stopReason);
        writer.WriteNull("stop_sequence");

        writer.WritePropertyName("usage");
        writer.WriteStartObject();
        writer.WriteNumber("input_tokens", inputTokens ?? 0);
        writer.WriteNumber("output_tokens", outputTokens ?? 0);
        writer.WriteEndObject();

        writer.WriteEndObject();
        writer.Flush();
        return buffer.ToArray();
    }

    private static void WriteRawJsonOrEmptyObject(Utf8JsonWriter writer, string json)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
                if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                {
                    parsed.RootElement.WriteTo(writer);
                    return;
                }
            }
            catch (JsonException) { }
        }
        writer.WriteStartObject();
        writer.WriteEndObject();
    }

    private static string MapStopReason(string? finishReason, bool hasToolCalls) => finishReason switch
    {
        "stop" => "end_turn",
        "length" => "max_tokens",
        "tool_calls" or "function_call" => "tool_use",
        "content_filter" => "refusal",
        _ => hasToolCalls ? "tool_use" : "end_turn"
    };

    public static async Task<(long? InputTokens, long? OutputTokens)> TranslateOpenAiStreamToAnthropicAsync(
        Stream upstreamStream,
        NetworkStream clientStream,
        string modelAlias,
        long maxResponseBytes,
        CancellationToken deadlineToken)
    {
        using var reader = new StreamReader(upstreamStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16 * 1024, leaveOpen: true);

        var messageStarted = false;
        var completedCleanly = false;
        var currentBlockIndex = -1;
        string? currentBlockType = null;
        var activeToolIndex = -1;
        string? finishReason = null;
        var sawToolCalls = false;
        long? inputTokens = null;
        long? outputTokens = null;
        long totalBytes = 0;

        async Task CloseActiveBlockAsync()
        {
            if (currentBlockType is not null)
            {
                var stopPayload = JsonSerializer.Serialize(new { type = "content_block_stop", index = currentBlockIndex });
                await WriteSseEventAsync(clientStream, "content_block_stop", stopPayload, deadlineToken).ConfigureAwait(false);
                currentBlockType = null;
            }
        }

        async Task EnsureMessageStartedAsync(string? rawId)
        {
            if (messageStarted) return;
            messageStarted = true;
            var msgId = !string.IsNullOrEmpty(rawId) && rawId.StartsWith("msg_", StringComparison.Ordinal)
                ? rawId
                : "msg_" + (string.IsNullOrEmpty(rawId) ? Guid.NewGuid().ToString("N") : rawId);
            var payload = JsonSerializer.Serialize(new
            {
                type = "message_start",
                message = new
                {
                    id = msgId,
                    type = "message",
                    role = "assistant",
                    model = modelAlias,
                    content = Array.Empty<object>(),
                    stop_reason = (string?)null,
                    stop_sequence = (string?)null,
                    usage = new { input_tokens = inputTokens ?? 0, output_tokens = 0 }
                }
            });
            await WriteSseEventAsync(clientStream, "message_start", payload, deadlineToken).ConfigureAwait(false);
        }

        while (true)
        {
            string? line;
            using (var idleTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadlineToken))
            {
                idleTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                try { line = await reader.ReadLineAsync(idleTimeout.Token).ConfigureAwait(false); }
                catch (Exception error) when (!deadlineToken.IsCancellationRequested && (error is IOException or HttpRequestException or OperationCanceledException))
                {
                    throw new UpstreamReadException(error is OperationCanceledException ? "upstream_timeout" : "stream_interrupted", error);
                }
            }
            if (line is null) break;

            totalBytes += Encoding.UTF8.GetByteCount(line) + 1;
            if (totalBytes > maxResponseBytes)
                throw new InvalidDataException("upstream_response_too_large");

            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
            data = data.Trim();
            if (data.Length == 0) continue;

            if (data == "[DONE]")
            {
                // The protocol sentinel does not prove that the HTTP body framing completed.
                // Drain through the reader so buffered tail bytes remain bounded and truncation is observed.
                var tail = new char[4096];
                while (true)
                {
                    using var idleTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadlineToken);
                    idleTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                    int read;
                    try { read = await reader.ReadAsync(tail.AsMemory(), idleTimeout.Token).ConfigureAwait(false); }
                    catch (Exception error) when (!deadlineToken.IsCancellationRequested && (error is IOException or HttpRequestException or OperationCanceledException))
                    {
                        throw new UpstreamReadException(error is OperationCanceledException ? "upstream_timeout" : "stream_interrupted", error);
                    }
                    if (read == 0) break;
                    totalBytes += Encoding.UTF8.GetByteCount(tail.AsSpan(0, read));
                    if (totalBytes > maxResponseBytes) throw new InvalidDataException("upstream_response_too_large");
                }
                await EnsureMessageStartedAsync(null).ConfigureAwait(false);
                await CloseActiveBlockAsync().ConfigureAwait(false);
                var deltaPayload = JsonSerializer.Serialize(new
                {
                    type = "message_delta",
                    delta = new { stop_reason = MapStopReason(finishReason, sawToolCalls), stop_sequence = (string?)null },
                    usage = new { output_tokens = outputTokens ?? 0 }
                });
                await WriteSseEventAsync(clientStream, "message_delta", deltaPayload, deadlineToken).ConfigureAwait(false);
                await WriteSseEventAsync(clientStream, "message_stop", "{\"type\":\"message_stop\"}", deadlineToken).ConfigureAwait(false);
                completedCleanly = true;
                break;
            }

            using var chunkDoc = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 64 });
            var root = chunkDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) continue;

            var chunkId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String ? idProp.GetString() : null;
            if (root.TryGetProperty("usage", out var usageProp) && usageProp.ValueKind == JsonValueKind.Object)
            {
                if (usageProp.TryGetProperty("prompt_tokens", out var pt) && pt.ValueKind == JsonValueKind.Number && pt.TryGetInt64(out var ptv))
                    inputTokens = ptv;
                if (usageProp.TryGetProperty("completion_tokens", out var ct) && ct.ValueKind == JsonValueKind.Number && ct.TryGetInt64(out var ctv))
                    outputTokens = ctv;
            }

            await EnsureMessageStartedAsync(chunkId).ConfigureAwait(false);

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                continue;

            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var frProp) && frProp.ValueKind == JsonValueKind.String)
                finishReason = frProp.GetString();

            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                continue;

            if (delta.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
            {
                var text = contentProp.GetString();
                if (text is not null)
                {
                    if (currentBlockType != "text")
                    {
                        await CloseActiveBlockAsync().ConfigureAwait(false);
                        currentBlockIndex++;
                        currentBlockType = "text";
                        var startPayload = JsonSerializer.Serialize(new
                        {
                            type = "content_block_start",
                            index = currentBlockIndex,
                            content_block = new { type = "text", text = "" }
                        });
                        await WriteSseEventAsync(clientStream, "content_block_start", startPayload, deadlineToken).ConfigureAwait(false);
                    }
                    if (text.Length > 0)
                    {
                        var deltaPayload = JsonSerializer.Serialize(new
                        {
                            type = "content_block_delta",
                            index = currentBlockIndex,
                            delta = new { type = "text_delta", text }
                        });
                        await WriteSseEventAsync(clientStream, "content_block_delta", deltaPayload, deadlineToken).ConfigureAwait(false);
                    }
                }
            }

            if (delta.TryGetProperty("tool_calls", out var tcProp) && tcProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var tc in tcProp.EnumerateArray())
                {
                    if (tc.ValueKind != JsonValueKind.Object) continue;
                    sawToolCalls = true;
                    var tcIdx = tc.TryGetProperty("index", out var idxProp) && idxProp.ValueKind == JsonValueKind.Number && idxProp.TryGetInt32(out var idxVal) ? idxVal : 0;
                    var tcId = tc.TryGetProperty("id", out var tcIdProp) && tcIdProp.ValueKind == JsonValueKind.String ? tcIdProp.GetString() : null;
                    string? fnName = null;
                    string? fnArgs = null;
                    if (tc.TryGetProperty("function", out var fnProp) && fnProp.ValueKind == JsonValueKind.Object)
                    {
                        if (fnProp.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                            fnName = nameProp.GetString();
                        if (fnProp.TryGetProperty("arguments", out var argsProp) && argsProp.ValueKind == JsonValueKind.String)
                            fnArgs = argsProp.GetString();
                    }

                    if (currentBlockType != "tool_use" || activeToolIndex != tcIdx || !string.IsNullOrEmpty(tcId))
                    {
                        await CloseActiveBlockAsync().ConfigureAwait(false);
                        currentBlockIndex++;
                        currentBlockType = "tool_use";
                        activeToolIndex = tcIdx;
                        var startPayload = JsonSerializer.Serialize(new
                        {
                            type = "content_block_start",
                            index = currentBlockIndex,
                            content_block = new
                            {
                                type = "tool_use",
                                id = tcId ?? ("toolu_" + Guid.NewGuid().ToString("N")[..12]),
                                name = fnName ?? "",
                                input = new { }
                            }
                        });
                        await WriteSseEventAsync(clientStream, "content_block_start", startPayload, deadlineToken).ConfigureAwait(false);
                    }

                    if (!string.IsNullOrEmpty(fnArgs))
                    {
                        var deltaPayload = JsonSerializer.Serialize(new
                        {
                            type = "content_block_delta",
                            index = currentBlockIndex,
                            delta = new { type = "input_json_delta", partial_json = fnArgs }
                        });
                        await WriteSseEventAsync(clientStream, "content_block_delta", deltaPayload, deadlineToken).ConfigureAwait(false);
                    }
                }
            }
        }

        if (!completedCleanly)
            throw new UpstreamReadException("stream_interrupted");

        await clientStream.WriteAsync(Encoding.ASCII.GetBytes("0\r\n\r\n"), deadlineToken).ConfigureAwait(false);
        return (inputTokens, outputTokens);
    }

    internal sealed class UpstreamReadException(string code, Exception? innerException = null) : IOException(code, innerException)
    {
        public string Code { get; } = code;
    }

    private static async Task WriteSseEventAsync(NetworkStream clientStream, string eventName, string jsonData, CancellationToken token)
    {
        var sseText = "event: " + eventName + "\ndata: " + jsonData + "\n\n";
        var bytes = Encoding.UTF8.GetBytes(sseText);
        var header = Encoding.ASCII.GetBytes(bytes.Length.ToString("x", CultureInfo.InvariantCulture) + "\r\n");
        await clientStream.WriteAsync(header, token).ConfigureAwait(false);
        await clientStream.WriteAsync(bytes, token).ConfigureAwait(false);
        await clientStream.WriteAsync(Encoding.ASCII.GetBytes("\r\n"), token).ConfigureAwait(false);
    }
}
