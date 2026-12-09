using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;

namespace AgentLauncher.Host.Tests;

// Pure projection checks. Production discovery is reachable only through
// AuthorityStatus's verified proof path; these fixtures cannot create SCM,
// service-process or fixed-store evidence.
internal static class AuthorityDiscoveryChecks
{
    private const string OperationId = "2d882da9-a217-4c93-965c-28b89584db8f";
    private const string ProductVersion = "0.1.0-alpha.1";

    internal static IReadOnlyList<OwnershipCheckResult> Run(string schemas)
    {
        var registry = ContractRegistry.Load(schemas);
        var results = new List<OwnershipCheckResult>();

        Check("F06 service discovery exposes only verified descriptor and process evidence", evidence =>
        {
            var status = VerifiedStatus();
            var authority = Descriptor(status, out var server);
            var discovered = AuthorityDiscovery.Create(OperationId, registry, status, authority, server, Digest("record"));
            Require(discovered.State == "provisioned" && discovered.ExitCode == 0 && discovered.AuthorityReady &&
                !discovered.ExecutionAvailable && discovered.Error is null && discovered.Blockers.IsEmpty,
                "A verified service projection did not produce closed discovery readiness.");
            Require(discovered.Authority == authority && discovered.Server == server &&
                discovered.RecordDigest == Digest("record") && discovered.PayloadDigest == Digest("payload") &&
                discovered.ServiceConfigurationDigest == Digest("configuration"),
                "Discovery lost the verified descriptor, process, record or receipt bindings.");
            evidence["descriptor"] = discovered.Authority;
            evidence["server"] = discovered.Server;
            evidence["executionAvailable"] = false;
        });

        Check("F06 service discovery withholds every descriptor until status is verified", evidence =>
        {
            var status = VerifiedStatus() with
            {
                State = "unavailable", CurrentHealth = "identity-unverified", AuthorityReady = false,
                Error = "HostAuthorityUnavailable", Blockers = [new("HostAuthorityUnavailable", "service-process", "unverified")]
            };
            var authority = Descriptor(status, out var server);
            var discovered = AuthorityDiscovery.Create(OperationId, registry, status, authority, server, Digest("record"));
            Require(discovered.State == "unavailable" && discovered.ExitCode == 4 && !discovered.AuthorityReady &&
                !discovered.ExecutionAvailable && discovered.Authority is null && discovered.Server is null &&
                discovered.RecordDigest is null && discovered.Error == "HostAuthorityUnavailable" && discovered.Blockers.Length == 1,
                "Unverified status leaked connectable discovery evidence or reported readiness.");
            evidence["withheld"] = true;
        });

        Check("F06 service discovery rejects mismatched descriptor and process evidence", evidence =>
        {
            var status = VerifiedStatus();
            var authority = Descriptor(status, out var server);
            var projections = new[]
            {
                AuthorityDiscovery.Create(OperationId, registry, status, authority with { BootIdentity = "other-boot" }, server, Digest("record")),
                AuthorityDiscovery.Create(OperationId, registry, status, authority with { AuthorityEpoch = Guid.NewGuid().ToString("D") }, server, Digest("record")),
                AuthorityDiscovery.Create(OperationId, registry, status, authority with { CoordinatorProcessIdentity = server.Identity with { Pid = server.Identity.Pid + 1 } }, server, Digest("record")),
                AuthorityDiscovery.Create(OperationId, registry, status, authority, server with { UserSid = "S-1-5-18" }, Digest("record")),
                AuthorityDiscovery.Create(OperationId, registry, status, authority with { ProtocolVersion = 2 }, server, Digest("record")),
                AuthorityDiscovery.Create(OperationId, registry,
                    status with { ProvisionedReceipt = status.ProvisionedReceipt! with { OperationId = Guid.NewGuid().ToString("D") } },
                    authority, server, Digest("record")),
                AuthorityDiscovery.Create(OperationId, registry, status, authority, server, "not-a-digest"),
            };
            foreach (var discovered in projections)
                Require(discovered.State == "unavailable" && discovered.ExitCode == 4 && !discovered.AuthorityReady &&
                    discovered.Authority is null && discovered.Server is null && discovered.Blockers.Length == 1,
                    "Mismatched discovery evidence became connectable.");
            evidence["refusedProjections"] = projections.Length;
        });

        Check("F06 service discovery rejects a noncanonical operation ID", evidence =>
        {
            var status = VerifiedStatus();
            var authority = Descriptor(status, out var server);
            foreach (var invalid in new[] { "", "not-a-uuid", OperationId.ToUpperInvariant(), OperationId.Replace("-", "") })
            {
                var refused = false;
                try { AuthorityDiscovery.Create(invalid, registry, status, authority, server, Digest("record")); }
                catch (ArgumentException) { refused = true; }
                Require(refused, "Discovery accepted a noncanonical operation ID.");
            }
            evidence["refusedOperationIds"] = 4;
        });

        Check("F06 manifest discovery binds SCM service PID, image and live writer evidence", evidence =>
        {
            var status = VerifiedStatus();
            var authority = Descriptor(status, out var server);
            var endpoint = "ChipDeck-Authority-" + new string('a', 64);
            authority = authority with { Endpoint = endpoint };
            var installRoot = @"C:\fixture\coordinator\bin\payload";
            var body = new ProvisioningManifestBody(1, authority.MachineIdentity, "3f2504e0-4f89-11d3-9a0c-0305e82c3301",
                "4876b995-cf18-4949-8492-0df6a3fce8e9", OperationId, Digest("plan"), Digest("request"),
                authority.AuthorityId, authority.AuthorityEpoch, authority.CoordinationStoreIdentity,
                AuthorityPlanning.ServiceName, AuthorityPlanning.AccountName,
                AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName), endpoint, installRoot,
                Digest("payload"), Digest("manifest"), Digest("manifest"), Digest("configuration"),
                "2026-12-07T00:00:00.000Z", 1, [server.UserSid]);
            var manifest = ProvisioningManifestContract.Read(ProvisioningManifestContract.Bytes(body));
            var service = new ServiceObservation("running")
            {
                ServiceSidType = 3, CurrentState = 4, ProcessId = (uint)server.Identity.Pid,
                ImagePath = "\"" + Path.Combine(installRoot, "AgentLauncher.Host.exe") + "\" authority serve",
            };
            var query = new ProvisioningQueryStatus(OperationId, "provisioned", 8, Digest("record"), true, authority, server);
            var discovered = AuthorityManifestDiscovery.Create(OperationId, manifest, service, query, registry);
            Require(discovered.State == "provisioned" && discovered.ExitCode == 0 && discovered.AuthorityReady &&
                !discovered.ExecutionAvailable && discovered.Authority == authority && discovered.Server == server &&
                discovered.RecordDigest == Digest("record") && discovered.PayloadDigest == Digest("payload") &&
                discovered.ServiceConfigurationDigest == Digest("configuration") &&
                discovered.PublishedAt == body.PublishedAt,
                "Manifest discovery lost the SCM, pipe or receipt bindings.");
            var refused = new[]
            {
                AuthorityManifestDiscovery.Create(OperationId, manifest, service with { ProcessId = (uint)server.Identity.Pid + 1 }, query, registry),
                AuthorityManifestDiscovery.Create(OperationId, manifest, service with { State = "stopped" }, query, registry),
                AuthorityManifestDiscovery.Create(OperationId, manifest, service with { ImagePath = @"C:\other\AgentLauncher.Host.exe" }, query, registry),
                AuthorityManifestDiscovery.Create(OperationId, manifest, service, query with { Revision = 7 }, registry),
                AuthorityManifestDiscovery.Create(OperationId, manifest, service, query with { Ready = false }, registry),
                AuthorityManifestDiscovery.Create(OperationId, manifest, service, query with { Server = server with { UserSid = "S-1-5-18" } }, registry),
                AuthorityManifestDiscovery.Create(OperationId, manifest, service, query with
                {
                    Authority = authority with { CoordinationStoreIdentity = "volume|fileid128:9" }
                }, registry),
                AuthorityManifestDiscovery.Create(OperationId, manifest, service, query with
                {
                    Authority = authority with { AuthorityEpoch = Guid.NewGuid().ToString("D") }
                }, registry),
            };
            foreach (var projection in refused)
                Require(projection.State == "unavailable" && projection.ExitCode == 4 && !projection.AuthorityReady &&
                    projection.Authority is null && projection.Server is null,
                    "Manifest discovery accepted unbound SCM or live-writer evidence.");
            evidence["manifest"] = manifest.Body;
            evidence["refusedProjections"] = refused.Length;
        });

        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?>();
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private static AuthorityStatusResult VerifiedStatus()
    {
        var authorityId = "e251d6f7-d279-46fe-b6b9-b89fcb02be45";
        var authorityEpoch = "12d0e572-098e-4a99-8e7a-0fae550b7d3a";
        var process = Process();
        var receipt = Receipt(process);
        return new(1, OperationId, "provisioned",
            new("4876b995-cf18-4949-8492-0df6a3fce8e9", Digest("plan"), Digest("request"), 8, "provisioned",
                authorityId, authorityEpoch),
            new(1, "4876b995-cf18-4949-8492-0df6a3fce8e9", OperationId, Digest("plan"), Digest("payload"),
                Digest("configuration"), "2026-12-07T00:00:00.000Z", "fixed-service-running-identity-verified"),
            "running", "running-identity-verified", [], null, true, false);
    }

    private static HostAuthorityDescriptor Descriptor(AuthorityStatusResult status, out ProcessEvidence server)
    {
        server = Process();
        return new(status.Provisioning!.AuthorityId, "fixture-machine", status.Provisioning.AuthorityEpoch,
            server.BootIdentity, server.Identity, "volume|fileid128:2", 1, 1, "fixture-endpoint", "starting");
    }

    private static ProvisioningReceipt Receipt(ProcessEvidence process) => new(1, "4876b995-cf18-4949-8492-0df6a3fce8e9",
        OperationId, Digest("plan"), Digest("request"), Digest("nonce"),
        "e251d6f7-d279-46fe-b6b9-b89fcb02be45", "12d0e572-098e-4a99-8e7a-0fae550b7d3a",
        "volume|fileid128:2", "volume|fileid128:3", Digest("payload"), Digest("manifest"), Digest("manifest"),
        Digest("configuration"), process, "2026-12-07T00:00:00.000Z", "fixed-service-running-identity-verified");

    private static ProcessEvidence Process()
    {
        var at = DateTime.UtcNow;
        var fileTime = at.ToFileTimeUtc();
        var startedAt = DateTime.FromFileTimeUtc(fileTime).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        return new(new(123, startedAt, Digest("executable")), fileTime.ToString(System.Globalization.CultureInfo.InvariantCulture),
            AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName), "1", "fixture-boot");
    }

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
