using System.Text.Json;
using System.Text.Json.Serialization;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

// A versioned local API. These routes deliberately do not claim New API wire compatibility.
internal static class ApiHubAdminApi
{
    private static readonly JsonSerializerOptions Json = new(Store.Json) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    internal static bool IsRead(string path) => path == "/admin/v1/state";
    internal static bool IsWrite(string path) => path is "/admin/v1/users/create" or "/admin/v1/users/update"
        or "/admin/v1/tokens/create" or "/admin/v1/tokens/update" or "/admin/v1/tokens/revoke" or "/admin/v1/legacy" or "/admin/v1/migrations/accept";

    internal static byte[] Execute(ApiHubAdminStore store, ApiHubAdminPrincipal principal, string path, byte[] body)
    {
        // Every operation checks the current stored role/revocation again under the persistence mutex.
        if (path == "/admin/v1/state") return JsonSerializer.SerializeToUtf8Bytes(store.Snapshot(principal.TokenId), Store.Json);
        if (body.Length > 65536) throw new ApiHubAdminException(413, "admin_request_too_large");
        using var document = JsonDocument.Parse(body); Unique(document.RootElement);
        object result;
        switch (path)
        {
            case "/admin/v1/users/create": result = store.CreateUser(Parse<ApiHubAdminCreateUser>(body), principal.TokenId); break;
            case "/admin/v1/users/update": store.UpdateUser(Parse<ApiHubAdminUpdateUser>(body), principal.TokenId); result = new { Saved = true }; break;
            case "/admin/v1/tokens/create": result = store.CreateToken(Parse<ApiHubAdminCreateToken>(body), principal.TokenId); break;
            case "/admin/v1/tokens/update": store.UpdateToken(Parse<ApiHubAdminUpdateToken>(body), principal.TokenId); result = new { Saved = true }; break;
            case "/admin/v1/tokens/revoke": store.RevokeToken(Parse<ApiHubAdminId>(body).Id, principal.TokenId); result = new { Saved = true }; break;
            case "/admin/v1/legacy": store.SetLegacyAccess(Parse<ApiHubAdminLegacy>(body).Enabled, principal.TokenId); result = new { Saved = true }; break;
            case "/admin/v1/migrations/accept": store.AcceptMigration(Parse<ApiHubAdminAcceptMigration>(body), principal.TokenId); result = new { Saved = true }; break;
            default: throw new ApiHubAdminException(404, "unknown_endpoint");
        }
        return JsonSerializer.SerializeToUtf8Bytes(result, Store.Json);
    }
    private static T Parse<T>(byte[] body) => JsonSerializer.Deserialize<T>(body, Json) ?? throw new ApiHubAdminException(400, "invalid_admin_request");
    private static void Unique(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            { if (!names.Add(property.Name)) throw new ApiHubAdminException(400, "duplicate_admin_field"); Unique(property.Value); }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) Unique(item);
    }
}
