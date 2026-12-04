using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class ApiHubManagedClientCredentials
{
    private readonly string root;
    private readonly ApiHubStore hub;
    private readonly ApiHubAdminStore admin;
    public ApiHubManagedClientCredentials(string root)
    { this.root = Path.GetFullPath(root); hub = new(root); admin = new(root); }
    public string Resolve(Guid profileId, string name, string model, HubLocalGatewaySettings settings) =>
        ResolveCore(profileId, name, model, settings, issueIfMissing: true)!;

    public string? ReadExisting(Guid profileId, string model, HubLocalGatewaySettings settings) =>
        ResolveCore(profileId, "", model, settings, issueIfMissing: false);

    private string? ResolveCore(Guid profileId, string name, string model, HubLocalGatewaySettings settings, bool issueIfMissing)
    {
        if (admin.IsMigrationPending) throw new InvalidOperationException("配置迁移未完成，暂不能写入客户端凭据。");
        if (admin.LegacyAccessKeyEnabled) return hub.Unprotect(settings.EncryptedAccessKey);
        var route = settings.Upstreams.SingleOrDefault(item => item.Id == profileId && item.Enabled && item.Models.ContainsKey(model));
        if (route is null || !route.Name.StartsWith("CCS ", StringComparison.Ordinal) || !model.StartsWith("ccs-", StringComparison.Ordinal))
            throw new InvalidOperationException("此配置没有可确认的独立上游授权，请先选择已授权的下游令牌；不能改用全权共享密钥。");
        var path = Path.Combine(root, "managed-client-credentials", profileId.ToString("N") + ".json");
        using var mutex = new Mutex(false, @"Local\AgentLauncher-client-key-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))));
        bool owned;
        try { owned = mutex.WaitOne(TimeSpan.FromSeconds(10)); } catch (AbandonedMutexException) { owned = true; }
        if (!owned) throw new IOException("客户端令牌正在更新。");
        try
        {
            if (!File.Exists(path) && (File.Exists(path + ".bak") || Directory.Exists(path)))
                throw new InvalidDataException("客户端凭据主文件缺失或路径无效，请核对保留的备份；不能自动重新发放令牌。");
            var saved = Store.Read<Credential>(path);
            if (saved is not null)
            {
                if (saved.ProfileId != profileId || saved.Model != model || saved.UpstreamId != route.Id) throw new InvalidDataException("客户端授权范围已变化，请撤销旧令牌并重新绑定。");
                var key = hub.Unprotect(saved.ProtectedKey); var principal = admin.Authenticate(key);
                if (principal.TokenId != saved.TokenId || principal.Role != ApiHubAdminRole.User || principal.Models.Length != 1 || principal.Models[0] != model
                    || principal.AllowedUpstreamIds is not { Length: 1 } allowed || allowed[0] != route.Id)
                    throw new InvalidDataException("已保存的客户端令牌权限不匹配。");
                return key;
            }
            if (!issueIfMissing) return null;
            const string username = "托管 CCS 客户端";
            var user = admin.Snapshot().Users.FirstOrDefault(item => item.Name == username && item.Role == ApiHubAdminRole.User && item.Enabled && item.MigrationMaximumUsd is null)
                ?? admin.CreateUser(new(username));
            var label = "客户端 " + name; if (label.Length > 80) label = label[..80];
            var token = admin.CreateScopedClientToken(user.Id, label.Trim(), [model], [route.Id]);
            try { Store.Save(path, new Credential(profileId, route.Id, model, token.Id, hub.Protect(token.Key))); }
            catch { admin.RevokeToken(token.Id); throw; }
            return token.Key;
        }
        finally { mutex.ReleaseMutex(); }
    }
    private sealed record Credential(Guid ProfileId, Guid UpstreamId, string Model, Guid TokenId, string ProtectedKey);
}
