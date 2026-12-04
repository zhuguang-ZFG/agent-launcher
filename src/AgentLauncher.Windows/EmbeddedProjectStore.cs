using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public sealed class EmbeddedProjectSettings
{
    public int SchemaVersion { get; set; } = 1;
    public string ProjectDirectory { get; set; } = "";
    public string ToolPath { get; set; } = "";
    public string SerialPort { get; set; } = "";
    public EmbeddedFlashProfile Profile { get; set; } = new();
}

public static class EmbeddedProjectStore
{
    private static string PathFor(string directory, string? dataRoot)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToUpperInvariant())));
        return Path.Combine(dataRoot ?? Store.Root, "embedded-projects", hash + ".json");
    }

    public static EmbeddedProjectSettings? Load(string projectDirectory, string? dataRoot = null)
    {
        var state = Store.Read<EmbeddedProjectSettings>(PathFor(projectDirectory, dataRoot));
        if (state is null) return null;
        Validate(state);
        if (!Path.TrimEndingDirectorySeparator(Path.GetFullPath(state.ProjectDirectory)).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("烧录配置与当前项目不匹配。");
        return state;
    }

    public static void Save(EmbeddedProjectSettings state, string? dataRoot = null)
    {
        Validate(state);
        var path = PathFor(state.ProjectDirectory, dataRoot);
        // Existing malformed files must be surfaced instead of overwritten.
        if (File.Exists(path)) _ = Load(state.ProjectDirectory, dataRoot);
        Store.Save(path, state);
    }

    private static void Validate(EmbeddedProjectSettings state)
    {
        if (state.SchemaVersion != 1 || !Path.IsPathFullyQualified(state.ProjectDirectory))
            throw new InvalidDataException("烧录配置版本或项目目录无效。");
        state.Profile.Validate();
        if (EmbeddedProbeAndFlasher.IsEspIdfManifestPath(state.Profile.FirmwarePath))
            _ = EmbeddedProbeAndFlasher.ValidateEspIdfSetup(state.Profile, state.ToolPath, state.SerialPort);
        else
            _ = EmbeddedProbeAndFlasher.BuildFlashCommand(state.Profile, state.ToolPath,
                string.IsNullOrWhiteSpace(state.SerialPort) ? null : state.SerialPort);
    }
}
