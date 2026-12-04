using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed record ApiHubResponse(int StatusCode, string Body);

public interface IApiHubTransport
{
    Task<ApiHubResponse> SendAsync(HubAccount account, string method, string path, string? body, CancellationToken ct = default);
}
