using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

internal sealed record CcSwitchSourceFile(string RelativePath, byte[] Content, string? LinkTarget = null);
internal sealed record CcSwitchSourceSnapshot(string SourcePath, Dictionary<string, JsonElement[]> Tables,
    CcSwitchSourceFile[] Files, string[] Notices);
internal sealed record CcSwitchArchivePayload(int Version, CcSwitchSourceSnapshot Source, ApiHubState BeforeState);
internal sealed record CcSwitchArchiveEnvelope(int Version, string ProtectedKey, byte[] Nonce, byte[] Tag,
    byte[] Ciphertext, string PayloadHash);

internal static class CcSwitchMigrationArchive
{
    internal const int MaximumBytes = 128 * 1024 * 1024;
    internal static void Write(string path, CcSwitchArchivePayload payload, ApiHubStore protector)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload, Store.Json);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            if (plain.Length > MaximumBytes) throw new InvalidDataException("迁移归档超过 128 MiB，尚未修改目标配置。");
            var nonce = RandomNumberGenerator.GetBytes(12); var tag = new byte[16]; var ciphertext = new byte[plain.Length];
            var hash = Convert.ToHexString(SHA256.HashData(plain));
            using var aes = new AesGcm(key, tag.Length);
            aes.Encrypt(nonce, plain, ciphertext, tag, Encoding.UTF8.GetBytes("AgentLauncher.CcSwitch.v1:" + hash));
            Store.Save(path, new CcSwitchArchiveEnvelope(1, protector.Protect(Convert.ToBase64String(key)), nonce, tag, ciphertext, hash));
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(key); }
    }

    internal static CcSwitchArchivePayload Read(string path, ApiHubStore protector)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > MaximumBytes * 2L) throw new InvalidDataException("迁移归档大小无效。");
        var envelope = JsonSerializer.Deserialize<CcSwitchArchiveEnvelope>(stream, Store.Json) ?? throw new InvalidDataException("迁移归档为空。");
        if (envelope.Version != 1 || envelope.Nonce.Length != 12 || envelope.Tag.Length != 16 || envelope.Ciphertext.Length > MaximumBytes || envelope.PayloadHash.Length != 64)
            throw new InvalidDataException("迁移归档版本或结构无效。");
        var key = Convert.FromBase64String(protector.Unprotect(envelope.ProtectedKey));
        var plain = new byte[envelope.Ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(envelope.Nonce, envelope.Ciphertext, envelope.Tag, plain, Encoding.UTF8.GetBytes("AgentLauncher.CcSwitch.v1:" + envelope.PayloadHash));
            if (Convert.ToHexString(SHA256.HashData(plain)) != envelope.PayloadHash) throw new InvalidDataException("迁移归档校验不一致。");
            var payload = JsonSerializer.Deserialize<CcSwitchArchivePayload>(plain, Store.Json) ?? throw new InvalidDataException("迁移归档内容为空。");
            if (payload.Version != 1) throw new InvalidDataException("迁移归档内容版本不受支持。");
            payload.BeforeState.Validate();
            return payload;
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
    }
}
