using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentLauncher.Host.Protocol;

public sealed class ContractRegistry
{
    private const string ReferencePrefix = "#/$defs/";
    private static readonly Regex DefinitionName = new(@"\A[A-Za-z][A-Za-z0-9]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex Uuid = new(@"\A[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Sha256 = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    private sealed record SchemaFile(string Path, string Sha256);
    private readonly Dictionary<string, (JsonElement Schema, SchemaFile File)> definitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> digests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Regex> patterns = new(StringComparer.Ordinal);

    private ContractRegistry() { }

    public static ContractRegistry Load(string directory)
        => LoadSources(Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal)
            .Select(path => (Path.GetFileName(path), File.ReadAllBytes(path))));

    // The coordinator never resolves protocol definitions from a caller-selected
    // path. These exact source bytes travel inside its digest-pinned assembly.
    public static ContractRegistry LoadEmbedded()
    {
        const string prefix = "ChipDeck.Contracts.";
        var assembly = typeof(ContractRegistry).Assembly;
        var sources = new List<(string, byte[])>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(name =>
            name.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(resource) ?? throw SchemaError("Missing embedded schema");
            RequireSchema(stream.Length is > 0 and <= 1_048_576, "Embedded schema exceeds its bound");
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            sources.Add((resource[prefix.Length..], bytes.ToArray()));
        }
        return LoadSources(sources);
    }

    private static ContractRegistry LoadSources(IEnumerable<(string Path, byte[] Bytes)> sources)
    {
        var registry = new ContractRegistry();
        foreach (var (path, bytes) in sources)
        {
            JsonElement file;
            try
            {
                file = WireJson.Parse(bytes);
            }
            catch (ContractError error)
            {
                throw SchemaError($"{Path.GetFileName(path)}: {error.Code}");
            }
            RequireSchema(file.ValueKind == JsonValueKind.Object && file.EnumerateObject().Count() == 1 &&
                file.Field("$defs").ValueKind == JsonValueKind.Object, "Expected one $defs object");
            var source = new SchemaFile(Path.GetFileName(path), WireJson.Hash(bytes));
            foreach (var definition in file.GetProperty("$defs").EnumerateObject())
            {
                RequireSchema(DefinitionName.IsMatch(definition.Name) &&
                    registry.definitions.TryAdd(definition.Name, (definition.Value, source)), $"Invalid definition {definition.Name}");
            }
        }

        RequireSchema(registry.definitions.Count > 0, "No definitions found");
        var checkedDefinitions = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in registry.definitions.Keys)
        {
            registry.InspectDefinition(name, visiting, checkedDefinitions);
            var files = new HashSet<SchemaFile>();
            registry.CollectFiles(name, files, new HashSet<string>(StringComparer.Ordinal));
            var manifest = JsonSerializer.SerializeToElement(new
            {
                rootContract = name,
                files = files.OrderBy(file => file.Path, StringComparer.Ordinal).Select(file => new { path = file.Path, sha256 = file.Sha256 }),
            });
            registry.digests.Add(name, WireJson.Hash(WireJson.CanonicalizeValue(manifest)));
        }
        return registry;
    }

    public string SchemaDigest(string name) =>
        digests.TryGetValue(name, out var digest) ? digest : throw new ContractError("UnknownContract");

    public JsonElement Decode(string name, ReadOnlySpan<byte> frame)
    {
        var value = WireJson.Parse(frame);
        ValidateParsed(name, value);
        return value;
    }

    public JsonElement Validate(string name, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined)
            throw new ContractError("InvalidJson");
        return Decode(name, Encoding.UTF8.GetBytes(value.GetRawText()));
    }

    private void ValidateParsed(string name, JsonElement value)
    {
        var schema = GetDefinition(name).Schema;
        var version = value.Field("protocolVersion");
        if (version.ValueKind != JsonValueKind.Undefined &&
            (version.ValueKind != JsonValueKind.Number || version.GetDouble() != 1))
            throw new ContractError("UnsupportedProtocolVersion");
        if (!Matches(schema, value) || !ContractSemantics.IsValid(name, value))
            throw new ContractError("InvalidContract", $"Invalid {name}");
    }

    private (JsonElement Schema, SchemaFile File) GetDefinition(string name) =>
        definitions.TryGetValue(name, out var definition) ? definition : throw new ContractError("UnknownContract");

    private void CollectFiles(string name, HashSet<SchemaFile> files, HashSet<string> visited)
    {
        if (!visited.Add(name))
            return;
        var (schema, file) = definitions[name];
        files.Add(file);
        foreach (var reference in ReferencedDefinitions(schema))
            CollectFiles(reference, files, visited);
    }

    private static IEnumerable<string> ReferencedDefinitions(JsonElement schema)
    {
        foreach (var field in schema.EnumerateObject())
        {
            switch (field.Name)
            {
                case "$ref":
                    yield return field.Value.GetString()![ReferencePrefix.Length..];
                    break;
                case "properties":
                    foreach (var property in field.Value.EnumerateObject())
                    foreach (var reference in ReferencedDefinitions(property.Value))
                        yield return reference;
                    break;
                case "oneOf":
                case "allOf":
                    foreach (var child in field.Value.EnumerateArray())
                    foreach (var reference in ReferencedDefinitions(child))
                        yield return reference;
                    break;
                case "items":
                case "not":
                case "additionalProperties" when field.Value.ValueKind == JsonValueKind.Object:
                    foreach (var reference in ReferencedDefinitions(field.Value))
                        yield return reference;
                    break;
            }
        }
    }

    private void InspectDefinition(string name, HashSet<string> visiting, HashSet<string> complete)
    {
        if (complete.Contains(name))
            return;
        RequireSchema(definitions.TryGetValue(name, out var definition), $"Unknown reference {name}");
        RequireSchema(visiting.Add(name), $"Cyclic reference {name}");
        Inspect(definition.Schema, visiting, complete);
        visiting.Remove(name);
        complete.Add(name);
    }

    private void Inspect(JsonElement schema, HashSet<string> visiting, HashSet<string> complete)
    {
        RequireSchema(schema.ValueKind == JsonValueKind.Object, "Expected schema object");
        var properties = schema.Field("properties");
        var additional = schema.Field("additionalProperties");
        foreach (var keyword in schema.EnumerateObject())
        {
            var argument = keyword.Value;
            switch (keyword.Name)
            {
                case "$ref":
                    RequireSchema(argument.ValueKind == JsonValueKind.String &&
                        argument.GetString()!.StartsWith(ReferencePrefix, StringComparison.Ordinal) &&
                        schema.EnumerateObject().Count() == 1, "Invalid reference");
                    InspectDefinition(argument.GetString()![ReferencePrefix.Length..], visiting, complete);
                    break;
                case "type":
                    RequireSchema(argument.ValueKind == JsonValueKind.String &&
                        argument.GetString() is "object" or "array" or "integer" or "number" or "string" or "boolean" or "null", "Invalid type");
                    if (argument.GetString() == "object")
                        RequireSchema(properties.ValueKind == JsonValueKind.Object &&
                            additional.ValueKind is JsonValueKind.False or JsonValueKind.Object, "Object schema must close its properties");
                    break;
                case "const":
                    break;
                case "enum":
                    RequireSchema(argument.ValueKind == JsonValueKind.Array && argument.GetArrayLength() > 0, "Invalid enum");
                    break;
                case "properties":
                    RequireSchema(argument.ValueKind == JsonValueKind.Object, "Invalid properties");
                    foreach (var property in argument.EnumerateObject())
                        Inspect(property.Value, visiting, complete);
                    break;
                case "required":
                    RequireSchema(argument.ValueKind == JsonValueKind.Array && properties.ValueKind == JsonValueKind.Object, "Invalid required");
                    var required = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var property in argument.EnumerateArray())
                        RequireSchema(property.ValueKind == JsonValueKind.String && properties.TryGetProperty(property.GetString()!, out _) &&
                            required.Add(property.GetString()!), "Invalid required property");
                    break;
                case "additionalProperties":
                    if (argument.ValueKind == JsonValueKind.False)
                        break;
                    RequireSchema(properties.ValueKind == JsonValueKind.Object && !properties.EnumerateObject().Any(),
                        "Typed maps require an empty properties object");
                    Inspect(argument, visiting, complete);
                    break;
                case "items":
                case "not":
                    Inspect(argument, visiting, complete);
                    break;
                case "oneOf":
                case "allOf":
                    RequireSchema(argument.ValueKind == JsonValueKind.Array && argument.GetArrayLength() > 0, $"Invalid {keyword.Name}");
                    foreach (var child in argument.EnumerateArray())
                        Inspect(child, visiting, complete);
                    break;
                case "minItems":
                case "maxItems":
                case "minLength":
                case "maxLength":
                    RequireSchema(IsSafeInteger(argument) && argument.GetDouble() >= 0, $"Invalid {keyword.Name}");
                    break;
                case "minimum":
                case "maximum":
                    RequireSchema(argument.ValueKind == JsonValueKind.Number, $"Invalid {keyword.Name}");
                    break;
                case "format":
                    RequireSchema(argument.ValueKind == JsonValueKind.String &&
                        argument.GetString() is "uuid" or "sha256" or "date-time", "Unknown format");
                    break;
                case "pattern":
                    RequireSchema(argument.ValueKind == JsonValueKind.String, "Invalid pattern");
                    var pattern = argument.GetString()!;
                    try
                    {
                        if (!patterns.ContainsKey(pattern))
                            patterns.Add(pattern, new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.ECMAScript, TimeSpan.FromSeconds(1)));
                    }
                    catch (ArgumentException)
                    {
                        throw SchemaError("Invalid pattern");
                    }
                    break;
                default:
                    throw SchemaError($"Unsupported schema keyword {keyword.Name}");
            }
        }
    }

    private bool Matches(JsonElement schema, JsonElement value)
    {
        var reference = schema.Field("$ref");
        if (reference.ValueKind == JsonValueKind.String)
        {
            var name = reference.GetString()![ReferencePrefix.Length..];
            return Matches(definitions[name].Schema, value) && ContractSemantics.IsValid(name, value);
        }
        foreach (var keyword in schema.EnumerateObject())
        {
            var argument = keyword.Value;
            var valid = keyword.Name switch
            {
                "type" => MatchesType(value, argument.GetString()!),
                "const" => Equal(argument, value),
                "enum" => argument.EnumerateArray().Any(option => Equal(option, value)),
                "oneOf" => argument.EnumerateArray().Where(child => Matches(child, value)).Take(2).Count() == 1,
                "allOf" => argument.EnumerateArray().All(child => Matches(child, value)),
                "not" => !Matches(argument, value),
                "properties" when value.ValueKind == JsonValueKind.Object => MatchesProperties(schema, argument, value),
                "required" when value.ValueKind == JsonValueKind.Object =>
                    argument.EnumerateArray().All(key => value.TryGetProperty(key.GetString()!, out _)),
                "additionalProperties" when value.ValueKind == JsonValueKind.Object &&
                    schema.Field("properties").ValueKind == JsonValueKind.Undefined && argument.ValueKind == JsonValueKind.False =>
                    !value.EnumerateObject().Any(),
                "items" when value.ValueKind == JsonValueKind.Array =>
                    value.EnumerateArray().All(item => Matches(argument, item)),
                "minItems" when value.ValueKind == JsonValueKind.Array => value.GetArrayLength() >= argument.GetDouble(),
                "maxItems" when value.ValueKind == JsonValueKind.Array => value.GetArrayLength() <= argument.GetDouble(),
                "minimum" when value.ValueKind == JsonValueKind.Number => value.GetDouble() >= argument.GetDouble(),
                "maximum" when value.ValueKind == JsonValueKind.Number => value.GetDouble() <= argument.GetDouble(),
                "minLength" when value.ValueKind == JsonValueKind.String => RuneLength(value) >= argument.GetDouble(),
                "maxLength" when value.ValueKind == JsonValueKind.String => RuneLength(value) <= argument.GetDouble(),
                "format" when value.ValueKind == JsonValueKind.String => MatchesFormat(value.GetString()!, argument.GetString()!),
                "pattern" when value.ValueKind == JsonValueKind.String => MatchesPattern(value.GetString()!, argument.GetString()!),
                _ => true,
            };
            if (!valid)
                return false;
        }
        return true;
    }

    private bool MatchesProperties(JsonElement schema, JsonElement properties, JsonElement value)
    {
        var additional = schema.Field("additionalProperties");
        foreach (var field in value.EnumerateObject())
        {
            var fieldSchema = properties.TryGetProperty(field.Name, out var named) ? named : additional;
            if (fieldSchema.ValueKind == JsonValueKind.False ||
                (fieldSchema.ValueKind == JsonValueKind.Object && !Matches(fieldSchema, field.Value)))
                return false;
        }
        return true;
    }

    private bool MatchesPattern(string text, string pattern)
    {
        try
        {
            return patterns[pattern].IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            throw new ContractError("InvalidContract");
        }
    }

    private static int RuneLength(JsonElement value)
    {
        var count = 0;
        foreach (var _ in value.GetString()!.EnumerateRunes())
            count++;
        return count;
    }

    private static bool MatchesFormat(string value, string format) => format switch
    {
        "uuid" => Uuid.IsMatch(value),
        "sha256" => Sha256.IsMatch(value),
        "date-time" => DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var time) &&
            time.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) == value,
        _ => false,
    };

    private static bool Equal(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
            return false;
        return left.ValueKind switch
        {
            JsonValueKind.String => left.GetString() == right.GetString(),
            JsonValueKind.Number => left.GetDouble() == right.GetDouble() &&
                (!IsBinarySafeInteger(left.GetDouble()) || IsSafeInteger(right)),
            JsonValueKind.Array or JsonValueKind.Object =>
                WireJson.CanonicalizeValue(left).AsSpan().SequenceEqual(WireJson.CanonicalizeValue(right)),
            _ => true,
        };
    }

    private static bool MatchesType(JsonElement value, string type) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "integer" => IsSafeInteger(value),
        "number" => value.ValueKind == JsonValueKind.Number,
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => false,
    };

    private static bool IsBinarySafeInteger(double number) =>
        Math.Abs(number) <= WireJson.MaxSafeInteger && double.IsInteger(number);

    private static bool IsSafeInteger(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number || !IsBinarySafeInteger(value.GetDouble()))
            return false;

        // Match the original decimal value. Binary64 rounding can hide a fraction
        // at 1.0000000000000001 or underflow 1e-400 to 0.
        var raw = value.GetRawText().AsSpan();
        var exponentAt = raw.IndexOfAny('e', 'E');
        var mantissa = exponentAt < 0 ? raw : raw[..exponentAt];
        var pointAt = mantissa.IndexOf('.');
        if (exponentAt < 0 && pointAt < 0)
            return true;
        var fractionalDigits = pointAt < 0 ? 0 : mantissa.Length - pointAt - 1;
        var trailingZeroes = 0;
        var lastDigit = mantissa.Length - 1;
        for (; lastDigit >= 0 && mantissa[lastDigit] is '0' or '.'; lastDigit--)
            if (mantissa[lastDigit] == '0')
                trailingZeroes++;
        if (lastDigit < 0 || mantissa[lastDigit] == '-')
            return true;

        var exponent = exponentAt < 0 ? 0 : ReadExponent(raw[(exponentAt + 1)..]);
        return exponent + trailingZeroes >= fractionalDigits;
    }

    private static int ReadExponent(ReadOnlySpan<char> digits)
    {
        var negative = digits[0] == '-';
        if (digits[0] is '-' or '+')
            digits = digits[1..];
        var exponent = 0;
        foreach (var digit in digits)
        {
            exponent = exponent * 10 + digit - '0';
            // The significand cannot contain this many digits in a bounded frame.
            if (exponent > WireJson.MaxFrameBytes)
                break;
        }
        return negative ? -exponent : exponent;
    }

    private static void RequireSchema(bool condition, string message)
    {
        if (!condition)
            throw SchemaError(message);
    }

    private static ContractError SchemaError(string message) => new("InvalidSchema", message);
}

internal static class JsonFields
{
    internal static JsonElement Field(this JsonElement json, string key) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(key, out var field) ? field : default;

    internal static bool Has(this JsonElement json, string key) => json.Field(key).ValueKind != JsonValueKind.Undefined;

    internal static string? Text(this JsonElement json, string key) => json.Field(key).ValueKind == JsonValueKind.String
        ? json.GetProperty(key).GetString() : null;

    internal static long Integer(this JsonElement json, string key) => (long)json.GetProperty(key).GetDouble();
}
