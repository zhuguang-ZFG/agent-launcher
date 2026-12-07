using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Host.Protocol;

var fixtureCount = 0;
var canonicalCount = 0;
var scenarioCount = 0;
var passed = 0;
var failed = 0;

try
{
    var root = args.Length == 1 ? Path.GetFullPath(args[0]) : FindRepository();
    var corpus = Path.Combine(root, "tests", "platform", "contracts");
    var registry = ContractRegistry.Load(Path.Combine(root, "packages", "contracts", "schemas"));
    var fixtureIds = new HashSet<string>(StringComparer.Ordinal);
    foreach (var file in Directory.EnumerateFiles(Path.Combine(corpus, "fixtures"), "*.json").Order(StringComparer.Ordinal))
    {
        using var fixtures = JsonDocument.Parse(File.ReadAllBytes(file));
        Require(fixtures.RootElement.GetArrayLength() > 0, $"Empty fixture file {Path.GetFileName(file)}");
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var id = fixture.GetProperty("id").GetString()!;
            Require(fixtureIds.Add(id), $"Duplicate fixture ID {id}");
            fixtureCount++;
            Check(id, () => CheckFixture(registry, fixture));
        }
    }
    Require(fixtureCount > 0, "No shared fixtures found");

    using var vectors = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(corpus, "canonical-vectors.json")));
    foreach (var vector in vectors.RootElement.EnumerateArray())
    {
        canonicalCount++;
        Check(vector.GetProperty("id").GetString()!, () =>
        {
            var raw = Encoding.UTF8.GetBytes(vector.GetProperty("raw").GetString()!);
            var expected = Encoding.UTF8.GetBytes(vector.GetProperty("canonical").GetString()!);
            Require(WireJson.Canonicalize(raw).AsSpan().SequenceEqual(expected), "Canonical UTF-8 bytes differ");
            Require(WireJson.Digest(raw) == Convert.ToHexStringLower(SHA256.HashData(expected)), "Canonical digest differs");
        });
    }
    Require(canonicalCount > 0, "No shared canonical vectors found");

    foreach (var scenarioFile in new[] { "compatibility", "input-admission", "input-sync", "session", "terminal", "terminal-settlement", "terminal-transfer" })
    {
        using var scenarios = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(corpus, "scenarios", scenarioFile + ".json")));
        Require(scenarios.RootElement.GetArrayLength() > 0, $"Empty scenario file {scenarioFile}");
        foreach (var scenario in scenarios.RootElement.EnumerateArray())
        {
            scenarioCount++;
            Check(scenario.GetProperty("id").GetString()!, () => ScenarioChecks.Run(registry, scenarioFile, scenario));
        }
    }
    Check("control request slots return after completion and failure", () => ScenarioChecks.CheckControlLimit(registry).GetAwaiter().GetResult());
    Check("frame sizes include UTF-8 bytes and allow the exact limit", () => ScenarioChecks.CheckFrameBoundaries(registry));
    Check("RFC 8785 Appendix B binary64 boundaries", ScenarioChecks.CheckCanonicalNumbers);
    Check("transitive schema manifests match frozen cross-runtime digests", () => ScenarioChecks.CheckSchemaDigests(registry));
}
catch (Exception error) when (error is not OutOfMemoryException)
{
    failed++;
    Console.Error.WriteLine(error.Message);
}

var exitCode = failed == 0 ? 0 : 1;
Console.WriteLine(JsonSerializer.Serialize(new { fixtureCount, canonicalCount, scenarioCount, passed, failed, exitCode }));
return exitCode;

void Check(string name, Action test)
{
    try
    {
        test();
        passed++;
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
        failed++;
        Console.Error.WriteLine($"{name}: {error.Message}");
    }
}

static void CheckFixture(ContractRegistry registry, JsonElement fixture)
{
    var forms = new[] { "input", "raw", "rawBase64" }.Where(key => fixture.TryGetProperty(key, out _)).ToArray();
    Require(forms.Length == 1, "Expected exactly one fixture input form");
    var input = fixture.GetProperty(forms[0]);
    var bytes = forms[0] switch
    {
        "input" => WireJson.Canonicalize(Encoding.UTF8.GetBytes(input.GetRawText())),
        "raw" => Encoding.UTF8.GetBytes(input.GetString()!),
        _ => Convert.FromBase64String(input.GetString()!),
    };
    var contract = fixture.GetProperty("contract").GetString()!;
    using var output = new StringWriter();
    using var diagnostic = new StringWriter();
    var dispatcher = new ProtocolDispatcher(registry, output, diagnostic);
    var calls = 0;
    var accepted = dispatcher.Dispatch(contract, bytes, value =>
    {
        calls++;
        return value;
    });
    if (fixture.GetProperty("valid").GetBoolean())
    {
        Require(accepted && calls == 1 && diagnostic.ToString().Length == 0, $"Valid frame rejected ({diagnostic})");
        Require(output.ToString().Length > 0, "Protocol output missing");
    }
    else
    {
        var code = fixture.TryGetProperty("error", out var error) ? error.GetString() : "InvalidContract";
        Require(!accepted && calls == 0 && output.ToString().Length == 0, "Rejected frame escaped validation");
        Require(diagnostic.ToString().TrimEnd('\r', '\n') == code, $"Expected {code}, got {diagnostic}");
    }
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static string FindRepository()
{
    for (var candidate = new DirectoryInfo(Directory.GetCurrentDirectory()); candidate is not null; candidate = candidate.Parent)
    {
        if (Directory.Exists(Path.Combine(candidate.FullName, "packages", "contracts", "schemas")))
            return candidate.FullName;
    }
    throw new InvalidOperationException("Pass the repository root containing the shared contract corpus");
}
