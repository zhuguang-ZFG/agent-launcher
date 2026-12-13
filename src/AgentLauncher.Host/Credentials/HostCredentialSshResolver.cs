using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Host.Executors;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Credentials;

// S02 executor projection: an executor SSH credential's secret is UTF-8 JSON
// {"destination": "...", "port": 2222, "identityFile": "..."}. Destination is
// required; port and identityFile are optional. Any other shape, a revoked or
// missing credential, or a store failure fails closed as CredentialUnavailable
// without leaking store internals. The resolved secret bytes are zeroed.
internal sealed class HostCredentialSshResolver(HostCredentialService service) : IExecutorCredentialResolver
{
    public ExecutorSshConnection Resolve(string credentialRef)
    {
        if (string.IsNullOrWhiteSpace(credentialRef))
            throw new ContractError("InvalidContract", "Executor credential reference is required.");
        HostResolvedCredential resolved;
        try
        {
            resolved = service.Resolve(credentialRef);
        }
        catch (HostCredentialException)
        {
            throw new ContractError("CredentialUnavailable", "Executor credential is unavailable.");
        }
        try
        {
            if (resolved.Ref.Id != credentialRef) throw Unavailable();
            return Parse(resolved.Secret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(resolved.Secret);
        }
    }

    // Strict decoding: replacement fallback would turn invalid bytes into
    // U+FFFD, which could pass destination checks inside otherwise valid JSON.
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static ExecutorSshConnection Parse(byte[] secret)
    {
        try
        {
            using var document = JsonDocument.Parse(StrictUtf8.GetString(secret));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Unavailable();
            string? destination = null;
            string? identityFile = null;
            int? port = null;
            foreach (var property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "destination":
                        if (destination is not null || property.Value.ValueKind != JsonValueKind.String) throw Unavailable();
                        destination = property.Value.GetString();
                        break;
                    case "port":
                        if (port is not null || property.Value.ValueKind != JsonValueKind.Number
                            || !property.Value.TryGetInt32(out var parsedPort)
                            || parsedPort is < 1 or > 65535) throw Unavailable();
                        port = parsedPort;
                        break;
                    case "identityFile":
                        if (identityFile is not null || property.Value.ValueKind != JsonValueKind.String) throw Unavailable();
                        identityFile = property.Value.GetString();
                        break;
                    default:
                        throw Unavailable();
                }
            }
            if (string.IsNullOrWhiteSpace(destination)
                || destination.Any(char.IsWhiteSpace)
                || destination.Any(char.IsControl))
                throw Unavailable();
            if (identityFile is not null && string.IsNullOrWhiteSpace(identityFile)) throw Unavailable();
            return new ExecutorSshConnection(destination, port, identityFile);
        }
        catch (JsonException)
        {
            throw Unavailable();
        }
        catch (DecoderFallbackException)
        {
            throw Unavailable();
        }
    }

    private static ContractError Unavailable() =>
        new("CredentialUnavailable", "Executor credential is unavailable.");
}
