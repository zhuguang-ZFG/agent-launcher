using System.Text.Json.Serialization;

namespace AgentLauncher.Core;

/// <summary>Named argument set verified against one exact CLI version. Every entry is passed as one argv element.</summary>
public sealed record ArgumentPreset(string AgentId, string Id, string Name, string Semantic, string[] Arguments, string? ValueLabel, string VerifiedVersion)
{
    public const string ValueToken = "{value}";
    public const int MaxArguments = 32;
    public const int MaxArgumentLength = 4096;

    public bool NeedsValue => !string.IsNullOrEmpty(ValueLabel);
    public ArgumentPreset Copy() => this with { Arguments = [.. Arguments] };

    /// <summary>Replaces the single value placeholder; presets without a placeholder ignore the value.</summary>
    public ArgumentPreset Fill(string? value)
    {
        if (!NeedsValue) return Copy();
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("该预设需要一个值；留空请改用“新会话”。");
        if (value.Contains('\0')) throw new InvalidDataException("参数值不能包含 NUL。");
        return this with { Arguments = Arguments.Select(argument => argument == ValueToken ? value : argument).ToArray() };
    }

    public string Preview => Arguments.Length == 0 ? "（无参数，使用 CLI 默认行为）" : string.Join(" ", Arguments.Select(argument => argument == ValueToken ? $"⟨{ValueLabel}⟩" : argument.Length == 0 ? "\"\"" : argument));
}

public sealed class AgentCapability
{
    [JsonRequired] public string AgentId { get; set; } = "";
    [JsonRequired] public string ProgramPath { get; set; } = "";
    [JsonRequired] public string Fingerprint { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Version { get; set; }
    [JsonRequired] public DateTimeOffset ProbedAt { get; set; }
    public string Note { get; set; } = "";

    [JsonIgnore] public IReadOnlyList<ArgumentPreset> Presets => AgentPresets.For(AgentId, Version);
    public AgentCapability Copy() => new() { AgentId = AgentId, ProgramPath = ProgramPath, Fingerprint = Fingerprint, Version = Version, ProbedAt = ProbedAt, Note = Note };
}

public static class AgentPresets
{
    // Historic verified-version constants are kept so the unmodified App still compiles; the retired CLI presets
    // themselves are gone. ChipDeck has no verified CLI version yet, so no preset is offered until one is probed.
    public const string OmpVerifiedVersion = "18.18.8";
    public const string OmpCurrentVerifiedVersion = "18.20.0";
    public const string CodexVerifiedVersion = "0.167.1";
    public const string ClaudeVerifiedVersion = "2.1.322";
    public const string AgyVerifiedVersion = "1.5.18";

    private static readonly ArgumentPreset[] all = [];

    public static IReadOnlyList<ArgumentPreset> All => [.. all.Where(preset => Agents.IsSupported(preset.AgentId))];

    /// <summary>Presets are offered only for the exact verified version; unknown or upgraded versions return none.</summary>
    public static IReadOnlyList<ArgumentPreset> For(string agentId, string? version) =>
        !Agents.IsSupported(agentId) || string.IsNullOrEmpty(version) ? [] : [.. all.Where(preset => preset.AgentId == agentId && string.Equals(preset.VerifiedVersion, version, StringComparison.Ordinal))];

    public static bool StructurallyValid(ArgumentPreset preset) =>
        preset.AgentId.Length > 0 && preset.Id.Length > 0 && preset.Name.Length > 0 && preset.Semantic.Length > 0 &&
        preset.Arguments.Length <= ArgumentPreset.MaxArguments &&
        preset.Arguments.All(argument => argument.Length <= ArgumentPreset.MaxArgumentLength && !argument.Contains('\0')) &&
        preset.Arguments.Count(argument => argument == ArgumentPreset.ValueToken) == (preset.NeedsValue ? 1 : 0);
}

public static class AgentVersion
{
    /// <summary>Extracts a bounded version token from version output such as "omp/18.18.8" or "codex-cli 0.167.1".</summary>
    public static string? Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(64))
            foreach (var raw in line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(32))
            {
                var token = raw;
                var slash = token.LastIndexOf('/');
                if (slash >= 0) token = token[(slash + 1)..];
                if (token.StartsWith('v') || token.StartsWith('V')) token = token[1..];
                if (token.Length is < 1 or > 32 || !char.IsAsciiDigit(token[0])) continue;
                if (!token.All(character => char.IsAsciiDigit(character) || character is '.' or '-' or '+')) continue;
                return token;
            }
        return null;
    }
}
