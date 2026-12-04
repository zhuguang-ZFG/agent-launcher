using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class ClashProfileMaterializer
{
    public static string ReadEffectiveSource(ClashProfileEntry profile)
    {
        var source = ClashProfileSecrets.Unprotect(profile.EncryptedConfig);
        if (profile.EncryptedEnhancements.Length == 0) return source;
        var bundle = JsonSerializer.Deserialize<ClashEnhancementBundle>(ClashProfileSecrets.Unprotect(profile.EncryptedEnhancements), Store.Json)
            ?? throw new InvalidDataException("代理增强附件无法读取。");
        return ClashProfileEnhancer.Apply(source, bundle);
    }
}
