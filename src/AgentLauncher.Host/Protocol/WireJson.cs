using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentLauncher.Host.Protocol;

public sealed class ContractError(string code, string? message = null) : Exception(message ?? code)
{
    public string Code { get; } = code;
    // Set only when a request may already have changed Host state. The CLI uses this
    // separate signal to keep the frozen operation instead of falling back locally.
    public bool HostMayHaveMutated { get; init; }
}

public static class WireJson
{
    public const int MaxFrameBytes = 1024 * 1024;
    public const int MaxDepth = 64;
    internal const long MaxSafeInteger = 9_007_199_254_740_991;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static JsonElement Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxFrameBytes)
            throw new ContractError("FrameTooLarge");

        try
        {
            // The reader validates JSON syntax. Force decoding even of skipped strings and values.
            Utf8.GetCharCount(bytes);
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = MaxDepth + 1 });
            var containers = new Stack<HashSet<string>?>();
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                    case JsonTokenType.StartArray:
                        if (reader.CurrentDepth >= MaxDepth)
                            throw new ContractError("FrameTooDeep");
                        containers.Push(reader.TokenType == JsonTokenType.StartObject ? new(StringComparer.Ordinal) : null);
                        break;
                    case JsonTokenType.EndObject:
                    case JsonTokenType.EndArray:
                        containers.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                        if (!containers.Peek()!.Add(reader.GetString()!))
                            throw new ContractError("DuplicateJsonKey");
                        break;
                    case JsonTokenType.String:
                        reader.GetString();
                        break;
                    case JsonTokenType.Number:
                        if (!reader.TryGetDouble(out var number) || !double.IsFinite(number))
                            throw new ContractError("InvalidJson");
                        break;
                }
            }
            using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = MaxDepth });
            return document.RootElement.Clone();
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            throw new ContractError("InvalidJson");
        }
    }

    public static byte[] Canonicalize(ReadOnlySpan<byte> raw) => CanonicalizeValue(Parse(raw));

    public static string Digest(ReadOnlySpan<byte> raw) => Hash(Canonicalize(raw));

    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static byte[] CanonicalizeValue(JsonElement value)
    {
        var output = new StringBuilder();
        AppendValue(output, value);
        return Utf8.GetBytes(output.ToString());
    }

    private static void AppendValue(StringBuilder output, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                output.Append('{');
                var delimiter = "";
                foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    output.Append(delimiter);
                    AppendString(output, property.Name);
                    output.Append(':');
                    AppendValue(output, property.Value);
                    delimiter = ",";
                }
                output.Append('}');
                break;
            case JsonValueKind.Array:
                output.Append('[');
                var separator = "";
                foreach (var item in value.EnumerateArray())
                {
                    output.Append(separator);
                    AppendValue(output, item);
                    separator = ",";
                }
                output.Append(']');
                break;
            case JsonValueKind.String:
                AppendString(output, value.GetString()!);
                break;
            case JsonValueKind.Number:
                output.Append(FormatNumber(value.GetDouble()));
                break;
            case JsonValueKind.True:
                output.Append("true");
                break;
            case JsonValueKind.False:
                output.Append("false");
                break;
            case JsonValueKind.Null:
                output.Append("null");
                break;
            default:
                throw new ContractError("InvalidJson");
        }
    }

    private static void AppendString(StringBuilder output, string value)
    {
        output.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"': output.Append("\\\""); break;
                case '\\': output.Append("\\\\"); break;
                case '\b': output.Append("\\b"); break;
                case '\f': output.Append("\\f"); break;
                case '\n': output.Append("\\n"); break;
                case '\r': output.Append("\\r"); break;
                case '\t': output.Append("\\t"); break;
                case < ' ': output.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: output.Append(character); break;
            }
        }
        output.Append('"');
    }

    private static string FormatNumber(double number)
    {
        if (number == 0)
            return "0";

        // .NET's round-trip formatter supplies the shortest significand. Apply the
        // ECMAScript decimal-point and exponent presentation to those digits.
        var sign = number < 0 ? "-" : "";
        var shortest = Math.Abs(number).ToString("R", CultureInfo.InvariantCulture);
        var exponentIndex = shortest.IndexOf('E');
        var significand = exponentIndex < 0 ? shortest : shortest[..exponentIndex];
        var exponent = exponentIndex < 0 ? 0 : int.Parse(shortest.AsSpan(exponentIndex + 1), CultureInfo.InvariantCulture);
        var dotIndex = significand.IndexOf('.');
        var decimalPosition = (dotIndex < 0 ? significand.Length : dotIndex) + exponent;
        var digitsWithLeadingZeros = significand.Replace(".", "", StringComparison.Ordinal);
        var digits = digitsWithLeadingZeros.TrimStart('0');
        decimalPosition -= digitsWithLeadingZeros.Length - digits.Length;
        digits = digits.TrimEnd('0');

        if (decimalPosition is > 0 and <= 21)
            return sign + (decimalPosition >= digits.Length
                ? digits + new string('0', decimalPosition - digits.Length)
                : digits.Insert(decimalPosition, "."));
        if (decimalPosition is > -6 and <= 0)
            return sign + "0." + new string('0', -decimalPosition) + digits;

        exponent = decimalPosition - 1;
        var significandText = digits.Length == 1 ? digits : digits.Insert(1, ".");
        return sign + significandText + "e" + (exponent >= 0 ? "+" : "") + exponent.ToString(CultureInfo.InvariantCulture);
    }
}
