using System.Text.Json.Nodes;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Tests;

// User-facing root claim refusals. Every discovery projection here is synthetic
// and not ready, so neither the fixed service, a coordinator pipe nor a
// production root is reachable from these cases.
internal static class AuthorityRootClaimChecks
{
    private const string OperationId = "2d882da9-a217-4c93-965c-28b89584db8f";
    private const string ProductVersion = "0.1.0-alpha.1";

    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch, string schemaDirectory)
    {
        var parent = ValidateScratch(scratch);
        var registry = ContractRegistry.Load(schemaDirectory);
        var results = new List<OwnershipCheckResult>();

        Check("F06 root claim rejects malformed options before discovery or root mutation", evidence =>
        {
            var existing = NewDirectory(parent, "root-claim-options");
            var missing = Path.Combine(parent, "root-claim-missing-" + Guid.NewGuid().ToString("N"));
            var malformed = new[]
            {
                new[] { "--root", existing, "--accept-root" },
                new[] { "--operation-id", OperationId, "--accept-root" },
                new[] { "--operation-id", OperationId, "--root", existing },
                new[] { "--operation-id", "invalid", "--root", existing, "--accept-root" },
                new[] { "--operation-id", OperationId.ToUpperInvariant(), "--root", existing, "--accept-root" },
                new[] { "--operation-id", OperationId, "--root", "relative-root", "--accept-root" },
                new[] { "--operation-id", OperationId, "--root", missing, "--accept-root" },
                new[] { "--operation-id", OperationId, "--root", existing, "--accept-root", "--accept-root" },
                new[] { "--operation-id", OperationId, "--root", existing, "--operation-id", OperationId, "--accept-root" },
                new[] { "--operation-id", OperationId, "--root", existing, "--accept-root", "--path", existing },
                new[] { "--operation-id", OperationId, "--root", existing, "--accept-root", "stray" },
                new[] { "--operation-id", "--root", existing, "--accept-root" },
            };
            foreach (var arguments in malformed)
                Require(!AuthorityRootClaim.TryParse(arguments, out var parsed, out _) && parsed is null,
                    "claim-root accepted malformed arguments: " + string.Join(' ', arguments));
            Require(!Directory.Exists(missing) && !Directory.EnumerateFileSystemEntries(existing).Any(),
                "A refused claim-root invocation created or wrote a root.");
            evidence["refusedInvocations"] = malformed.Length;
            evidence["rootFilesCreated"] = 0;
            evidence["discoveryReached"] = false;
        });

        Check("F06 root claim refuses unavailable discovery without touching the root", evidence =>
        {
            var root = NewDirectory(parent, "root-claim-unavailable");
            var arguments = Parse(root);
            var discovery = AuthorityDiscovery.Create(OperationId, registry, Status("not-provisioned"), null, null, null);
            Require(discovery.State == "not-provisioned" && !discovery.AuthorityReady && discovery.ExitCode == 4,
                "The synthetic absence projection did not withhold readiness.");
            var outcome = AuthorityRootClaim.Claim(arguments, discovery, registry, ProductVersion);
            var payload = JsonNode.Parse(outcome.Json)!;
            Require(outcome.ExitCode == 4 && payload["state"]!.GetValue<string>() == "not-provisioned" &&
                payload["authorityReady"]!.GetValue<bool>() == false &&
                payload["executionAvailable"]!.GetValue<bool>() == false &&
                payload["authority"] is null && payload["server"] is null,
                "Unavailable discovery was not returned unchanged as a bounded refusal.");
            Require(!Directory.EnumerateFileSystemEntries(root).Any(),
                "Unavailable discovery touched the user root before any service admission.");
            evidence["discoveryState"] = payload["state"]!.GetValue<string>();
            evidence["rootFilesCreated"] = 0;
            evidence["serviceAdmissionAttempted"] = false;
        });

        Check("F06 root claim does not treat a provisioned state as ready discovery", evidence =>
        {
            var root = NewDirectory(parent, "root-claim-not-ready");
            var arguments = Parse(root);
            // A provisioned state can still lack verified service evidence; its exit
            // code is 0, so the claim must require authorityReady itself.
            var discovery = AuthorityDiscovery.Create(OperationId, registry, Status("provisioned"), null, null, null);
            Require(discovery.State == "provisioned" && !discovery.AuthorityReady && discovery.ExitCode == 0 &&
                discovery.Authority is null && discovery.Server is null,
                "The synthetic not-ready projection lost its unverified state.");
            var outcome = AuthorityRootClaim.Claim(arguments, discovery, registry, ProductVersion);
            Require(outcome.ExitCode == 4 && !Directory.EnumerateFileSystemEntries(root).Any(),
                "A provisioned but unverified service was used to claim the root.");
            evidence["discoveryState"] = "provisioned";
            evidence["authorityReady"] = false;
            evidence["rootFilesCreated"] = 0;
        });

        Check("F06 root claim publishes only after isolated service admission", evidence =>
        {
            var run = NewDirectory(parent, "root-claim-success");
            var coordination = NewDirectory(run, "coordination");
            var root = NewDirectory(run, "data-root");
            using var authority = HostAuthority.Open(coordination, registry, ProductVersion);
            authority.EnsureRootAdmissionQueryServerForTest();
            var recordPath = Path.Combine(coordination, ".chipdeck-authority.json");
            var before = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(recordPath)));
            var discovery = new AuthorityDiscoveryResult(1, OperationId, "provisioned", null, [],
                authority.Descriptor, authority.Process, before, Hash("payload"), Hash("configuration"),
                "2026-12-07T00:00:00.000Z", true, false);
            var outcome = AuthorityRootClaim.Claim(Parse(root), discovery, registry, ProductVersion);
            var payload = JsonNode.Parse(outcome.Json)!;
            Require(outcome.ExitCode == 0 && payload["state"]!.GetValue<string>() == "claimed" &&
                payload["authorityReady"]!.GetValue<bool>() && !payload["executionAvailable"]!.GetValue<bool>() &&
                payload["discoveryRecordDigest"]!.GetValue<string>() == before,
                "The isolated claim did not publish the pre-claim discovery snapshot.");
            Require(File.Exists(Path.Combine(root, ".chipdeck-root.json")) &&
                File.Exists(Path.Combine(root, ".chipdeck-owner.json")) &&
                File.Exists(Path.Combine(root, ".chipdeck-root.lock")) &&
                !File.Exists(Path.Combine(root, ".chipdeck-authority.json")),
                "The isolated claim did not publish exactly the user root files.");
            var after = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(recordPath)));
            Require(after != before, "The isolated claim did not advance the service record.");
            evidence["claimed"] = true;
            evidence["recordAdvanced"] = true;
            evidence["rootFilesCreated"] = 3;
        });
        Check("F06 root claim rejects discovery for another operation before touching the root", evidence =>
        {
            var root = NewDirectory(parent, "root-claim-operation-mismatch");
            var arguments = Parse(root);
            var discovery = AuthorityDiscovery.Create(OperationId, registry, Status("not-provisioned"), null, null, null)
                with { State = "provisioned", AuthorityReady = true, Error = null,
                    OperationId = "4876b995-cf18-4949-8492-0df6a3fce8e9" };
            var outcome = AuthorityRootClaim.Claim(arguments, discovery, registry, ProductVersion);
            Require(outcome.ExitCode == 4 && !Directory.EnumerateFileSystemEntries(root).Any(),
                "A discovery result for another operation reached service admission.");
            evidence["discoveryReached"] = false;
            evidence["rootFilesCreated"] = 0;
        });

        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?>
            {
                ["scope"] = "isolated-root-claim-argument-and-discovery-refusal",
                ["administratorDeploymentProof"] = false,
                ["nativeServiceStarted"] = false,
            };
            Console.Error.WriteLine("START " + name);
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { results.Add(new(name, false, error.ToString(), evidence)); }
            Console.Error.WriteLine($"END {name} (passed={results[^1].Passed})");
        }
    }

    private static RootClaimArguments Parse(string root)
    {
        Require(AuthorityRootClaim.TryParse(["--operation-id", OperationId, "--root", root, "--accept-root"],
            out var parsed, out var error), "Expected valid claim-root arguments: " + error);
        return parsed!;
    }

    private static AuthorityStatusResult Status(string state) => new(1, OperationId, state, null, null, "absent",
        "absent", [new PlanBlocker("HostAuthorityUnavailable", "coordination-store", "fixture absence")],
        "HostAuthorityUnavailable", false, false);

    private static string ValidateScratch(string path)
    {
        var physical = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var temporary = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        Require(Path.IsPathFullyQualified(path) && Directory.Exists(path) &&
            physical.StartsWith(temporary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            Path.GetRelativePath(temporary, physical).Split(Path.DirectorySeparatorChar)[0]
                .StartsWith("AgentLauncher-tests-", StringComparison.Ordinal), "Scratch must be an isolated AgentLauncher-tests directory under TEMP.");
        for (var ancestor = new DirectoryInfo(physical); ancestor is not null; ancestor = ancestor.Parent)
        {
            Require((ancestor.Attributes & FileAttributes.ReparsePoint) == 0, "Scratch cannot traverse a reparse point.");
            if (StringComparer.OrdinalIgnoreCase.Equals(ancestor.FullName.TrimEnd(Path.DirectorySeparatorChar), temporary)) break;
        }
        return physical;
    }

    private static string NewDirectory(string parent, string prefix) => Directory.CreateDirectory(Path.Combine(parent,
        prefix + "-" + Guid.NewGuid().ToString("N"))).FullName;

    private static string Hash(string value) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
