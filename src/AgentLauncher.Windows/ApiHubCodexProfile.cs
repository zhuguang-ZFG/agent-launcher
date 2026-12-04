using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

/// <summary>Builds isolated Codex Responses profile bytes without reading or writing client files.</summary>
public static class ApiHubCodexProfile
{
    private const int MaximumCandidateBytes = 64 * 1024;
    private const int MaximumProfileNameLength = 64;
    private const int MaximumModelLength = 160;
    private const int MaximumEnvironmentVariableLength = 128;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly HashSet<string> ReservedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>Returns the Codex named-profile filename for a validated profile name.</summary>
    public static string GetFileName(string profileName)
    {
        ValidateProfileName(profileName);
        return profileName + ".config.toml";
    }

    /// <summary>
    /// Creates a UTF-8 TOML candidate for a named Codex profile. The optional credential field
    /// is an environment-variable name only; this method accepts and emits no secret value.
    /// </summary>
    public static byte[] CreateCandidate(string profileName, string baseUrl, string model, string? apiKeyEnvironmentVariable = null)
    {
        ValidateProfileName(profileName);
        var normalizedUrl = ValidateBaseUrl(baseUrl);
        ValidateModel(model);
        if (apiKeyEnvironmentVariable is not null) ValidateEnvironmentVariable(apiKeyEnvironmentVariable);

        var builder = new StringBuilder();
        builder.Append("model = ").Append(Quote(model)).Append('\n')
            .Append("model_provider = \"agent_launcher\"\n\n")
            .Append("[model_providers.agent_launcher]\n")
            .Append("name = \"Agent Launcher\"\n")
            .Append("base_url = ").Append(Quote(normalizedUrl)).Append('\n')
            .Append("wire_api = \"responses\"\n")
            .Append("requires_openai_auth = false\n");
        if (apiKeyEnvironmentVariable is not null)
            builder.Append("env_key = ").Append(Quote(apiKeyEnvironmentVariable)).Append('\n');

        try
        {
            var candidate = StrictUtf8.GetBytes(builder.ToString());
            if (candidate.Length > MaximumCandidateBytes)
                throw new InvalidDataException("Codex profile candidate exceeds the size limit.");
            return candidate;
        }
        catch (EncoderFallbackException)
        {
            throw new InvalidDataException("Codex profile contains invalid Unicode text.");
        }
    }

    private static void ValidateProfileName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumProfileNameLength
            || !IsAsciiLetterOrDigit(value[0])
            || value.Any(character => !IsAsciiLetterOrDigit(character) && character is not ('_' or '-'))
            || ReservedFileNames.Contains(value))
            throw new InvalidDataException("Codex profile name is invalid.");
    }

    private static string ValidateBaseUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Codex provider URL is invalid.");
        try { return HubUrls.Normalize(value); }
        catch (InvalidDataException) { throw new InvalidDataException("Codex provider URL is invalid."); }
    }

    private static void ValidateModel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumModelLength || value.Any(char.IsControl))
            throw new InvalidDataException("Codex model name is invalid.");
    }

    private static void ValidateEnvironmentVariable(string value)
    {
        if (value.Length is < 1 or > MaximumEnvironmentVariableLength
            || !(value[0] == '_' || IsAsciiLetter(value[0]))
            || value.Skip(1).Any(character => character != '_' && !IsAsciiLetterOrDigit(character)))
            throw new InvalidDataException("Codex API-key environment variable name is invalid.");
    }

    private static bool IsAsciiLetter(char value) => value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
    private static bool IsAsciiLetterOrDigit(char value) => IsAsciiLetter(value) || value is >= '0' and <= '9';

    private static string Quote(string value)
    {
        var builder = new StringBuilder(value.Length + 2).Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\t': builder.Append("\\t"); break;
                case '\n': builder.Append("\\n"); break;
                case '\f': builder.Append("\\f"); break;
                case '\r': builder.Append("\\r"); break;
                default:
                    if (character < ' ' || character == '\u007f') builder.Append("\\u").Append(((int)character).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
                    else builder.Append(character);
                    break;
            }
        }
        return builder.Append('"').ToString();
    }
}
