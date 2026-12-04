using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AgentLauncher.Windows;

public sealed record LearningMessage(string Role, string Content);

public static class LearningModelClient
{
    public static async Task<string> SendAsync(HttpClient client, string endpoint, string apiKey, string model,
        IReadOnlyList<LearningMessage> conversation, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var root) || (root.Scheme != "https" && !(root.Scheme == "http" && root.IsLoopback))
            || root.UserInfo.Length != 0 || root.Query.Length != 0 || root.Fragment.Length != 0)
            throw new InvalidDataException("模型地址须为 HTTPS，或本机 HTTP 网关的 /v1 地址。");
        if (string.IsNullOrWhiteSpace(model) || model.Length > 200 || model.Any(char.IsControl)) throw new InvalidDataException("请输入模型名称。");
        if (conversation.Count is < 1 or > 40 || conversation.Any(m => m.Role is not ("user" or "assistant" or "system") || m.Content.Length > 64000)
            || conversation.Sum(m => m.Content.Length) > 200000) throw new InvalidDataException("对话太长，请清空对话后继续。");
        using var request = new HttpRequestMessage(HttpMethod.Post, root.AbsoluteUri.TrimEnd('/') + "/chat/completions");
        if (!string.IsNullOrWhiteSpace(apiKey)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            model, stream = false, max_tokens = 2048,
            messages = conversation.Select(m => new { role = m.Role, content = m.Content })
        }), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"模型请求失败：HTTP {(int)response.StatusCode}。请核对地址、模型与密钥；未自动重试。");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > 1024 * 1024) throw new InvalidDataException("模型响应超过 1 MiB 限制。");
            buffer.Write(chunk, 0, read);
        }
        using var json = JsonDocument.Parse(buffer.ToArray());
        if (!json.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0
            || !choices[0].TryGetProperty("message", out var message) || !message.TryGetProperty("content", out var text)
            || text.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(text.GetString()))
            throw new InvalidDataException("模型没有返回文本回答。");
        return text.GetString()!;
    }
}
