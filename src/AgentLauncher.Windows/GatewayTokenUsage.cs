using System.Text;
using System.Text.Json;

namespace AgentLauncher.Windows;

// Retains one bounded SSE event, never the complete generated text.
internal sealed class GatewayTokenUsage(string protocol)
{
    private const int MaximumEventBytes = 1024 * 1024;
    private readonly MemoryStream line = new();
    private readonly StringBuilder data = new();
    private long? input;
    private long? output;
    private bool terminal;
    private bool invalid;
    private bool finalAnthropicOutput;

    public void Append(ReadOnlySpan<byte> bytes)
    {
        foreach (var value in bytes)
        {
            if (value == '\n')
            {
                var text = Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
                line.SetLength(0);
                if (text.Length == 0) ProcessEvent();
                else if (text.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length + text.Length > MaximumEventBytes) { invalid = true; data.Clear(); }
                    else { if (data.Length > 0) data.Append('\n'); data.Append(text.AsSpan(5).TrimStart()); }
                }
            }
            else if (line.Length < MaximumEventBytes) line.WriteByte(value);
            else invalid = true;
        }
    }

    public (long? Input, long? Output) Complete()
    {
        if (invalid || line.Length != 0 || data.Length != 0 || !terminal || protocol == "anthropic" && !finalAnthropicOutput) return (null, null);
        return (input, output);
    }

    private void ProcessEvent()
    {
        if (data.Length == 0) return;
        var text = data.ToString(); data.Clear();
        if (text == "[DONE]") { terminal = true; return; }
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            var type = root.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : "";
            if (type is "error" or "response.failed" or "response.incomplete") { invalid = true; return; }
            var (nextInput, nextOutput) = Read(root, protocol);
            if (nextInput is not null) input = nextInput;
            if (nextOutput is not null) output = nextOutput;
            if (type == "message_delta" && nextOutput is not null) finalAnthropicOutput = true;
            if (type is "message_stop" or "response.completed") terminal = true;
            if (protocol == "gemini" && root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array
                && candidates.EnumerateArray().Any(candidate => candidate.TryGetProperty("finishReason", out var finish) && finish.ValueKind == JsonValueKind.String)) terminal = true;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or OverflowException) { invalid = true; }
    }

    public static (long? Input, long? Output) ReadJson(string protocol, ReadOnlyMemory<byte> bytes, bool embeddings = false)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (embeddings && doc.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                return (Count(usage, "prompt_tokens") ?? Count(usage, "total_tokens"), 0);
            return Read(doc.RootElement, protocol);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or OverflowException) { return (null, null); }
    }
    public static long? ReadImageCount(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() is < 1 or > 10) return null;
            return data.EnumerateArray().All(item => item.ValueKind == JsonValueKind.Object
                && (item.TryGetProperty("b64_json", out var encoded) && encoded.ValueKind == JsonValueKind.String && encoded.GetString()!.Length > 0
                    || item.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String && url.GetString()!.Length > 0)) ? data.GetArrayLength() : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }

    private static (long? Input, long? Output) Read(JsonElement root, string protocol)
    {
        if (root.ValueKind != JsonValueKind.Object) return (null, null);
        if (root.TryGetProperty("response", out var response)) root = response;
        if (root.TryGetProperty("message", out var message)) root = message;
        if (protocol == "gemini")
        {
            if (!root.TryGetProperty("usageMetadata", out var meta)) return (null, null);
            var prompt = Count(meta, "promptTokenCount"); var completion = Count(meta, "candidatesTokenCount");
            if (completion is not null && meta.TryGetProperty("thoughtsTokenCount", out _))
                completion = Count(meta, "thoughtsTokenCount") is { } thoughts ? checked(completion.Value + thoughts) : null;
            return (prompt, completion);
        }
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return (null, null);
        var input = Count(usage, "input_tokens") ?? Count(usage, "prompt_tokens");
        var output = Count(usage, "output_tokens") ?? Count(usage, "completion_tokens");
        if (protocol == "anthropic" && input is not null)
            foreach (var key in new[] { "cache_creation_input_tokens", "cache_read_input_tokens" })
                if (usage.TryGetProperty(key, out _)) input = input is { } current && Count(usage, key) is { } cached ? checked(current + cached) : null;
        return (input, output);
    }
    private static long? Count(JsonElement value, string name) => value.TryGetProperty(name, out var count) && count.TryGetInt64(out var parsed) && parsed >= 0 ? parsed : null;
}
