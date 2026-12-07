using System.Reflection;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Tests;

internal static class CoordinatorServiceProcessProofChecks
{
    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch)
    {
        var results = new List<OwnershipCheckResult>();
        Check("F06 payload proof permits read execute rights and refuses each mutation right", evidence =>
        {
            foreach (var reads in new uint[] { 0x20000, 0x8, 0x001200A9, 0xA0120089 })
                Require(!CoordinatorServiceProcessProof.HasPayloadMutationRights(reads), "Read/execute rights were mistaken for payload writes.");
            foreach (var write in new uint[] { 0x40000000, 0x10000000, 0x10000, 0x40000, 0x80000, 0x2, 0x4, 0x10, 0x40, 0x100 })
                Require(CoordinatorServiceProcessProof.HasPayloadMutationRights(write) &&
                    CoordinatorServiceProcessProof.HasPayloadMutationRights(write | 0x001200A9), "A payload mutation right was permitted.");
            evidence["readMasks"] = 4;
            evidence["individuallyRefusedWriteRights"] = 10;
        });
        Check("F06 coordinator process proof factory accepts no synthetic identity input", evidence =>
        {
            var type = typeof(CoordinatorServiceProcessProof);
            var observe = type.GetMethod("Observe", BindingFlags.Static | BindingFlags.NonPublic);
            Require(observe is not null && observe.GetParameters().Length == 0 && observe.ReturnType == type,
                "The production proof factory must observe the fixed OS service without caller-supplied evidence.");
            Require(type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .All(constructor => constructor.IsPrivate),
                "A caller can construct a process proof from synthetic evidence.");
            Require(type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    .Where(method => method.Name is "Create" or "FromObservation" or "FromProcessEvidence")
                    .All(method => method.GetParameters().Length == 0),
                "A proof construction seam accepts supplied service or process evidence.");
            evidence["factory"] = "Observe()";
            evidence["constructorAccess"] = "private";
            evidence["syntheticEvidenceAccepted"] = false;
        });
        Check("F06 service handoff requires the sealed OS proof type", evidence =>
        {
            var handoff = typeof(HostAuthority).GetMethod("AcquireProvisioningHandoff",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Require(handoff is not null && handoff.GetParameters().Last().ParameterType == typeof(CoordinatorServiceProcessProof) &&
                handoff.ReturnType == typeof(HostAuthority),
                "Service takeover must require the sealed OS-derived proof and return the original authority owner.");
            var alternate = typeof(HostAuthority).GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                .Where(method => method.Name.Contains("Provisioning", StringComparison.Ordinal) && method.Name.Contains("Handoff", StringComparison.Ordinal))
                .ToArray();
            Require(alternate.Length == 1 && alternate[0] == handoff, "A second service handoff or test injection path was exposed.");
            evidence["handoffMethods"] = 1;
            evidence["proofType"] = nameof(CoordinatorServiceProcessProof);
            evidence["callerSuppliedProcessEvidenceAccepted"] = false;
        });

        Check("F06 coordinator process proof binds executable hash to exact manifest entry", evidence =>
        {
            var digest = new string('a', 64);
            using var manifest = System.Text.Json.JsonDocument.Parse("{\"files\":[{\"path\":\"AgentLauncher.Host.exe\",\"sha256\":\"" + digest + "\"}]}");
            CoordinatorServiceProcessProof.VerifyEntrypointManifestDigest(manifest.RootElement, digest);
            Refuse(() => CoordinatorServiceProcessProof.VerifyEntrypointManifestDigest(manifest.RootElement, new string('b', 64)));
            using var duplicate = System.Text.Json.JsonDocument.Parse("{\"files\":[" +
                "{\"path\":\"AgentLauncher.Host.exe\",\"sha256\":\"" + digest + "\"}," +
                "{\"path\":\"AgentLauncher.Host.exe\",\"sha256\":\"" + digest + "\"}]}");
            Refuse(() => CoordinatorServiceProcessProof.VerifyEntrypointManifestDigest(duplicate.RootElement, digest));
            using var misplaced = System.Text.Json.JsonDocument.Parse("{\"files\":[{\"path\":\"nested/AgentLauncher.Host.exe\",\"sha256\":\"" + digest + "\"}]}");
            Refuse(() => CoordinatorServiceProcessProof.VerifyEntrypointManifestDigest(misplaced.RootElement, digest));
            evidence["boundExactManifestEntries"] = 1;
            evidence["refused"] = new[] { "digest mismatch", "duplicate entrypoint", "nested entrypoint" };
        });

        Check("F06 fixed coordinator process proof uses only the read-only SCM observation", evidence =>
        {
            Require(OperatingSystem.IsWindows(), "The fixed coordinator service proof requires Windows SCM.");
            var before = Directory.Exists(scratch) ? Directory.GetFileSystemEntries(scratch).Order(StringComparer.Ordinal).ToArray() : [];
            var observation = CoordinatorServiceInspection.Observe();
            Require(observation.ServiceName == CoordinatorServiceInspection.ServiceName,
                "The SCM observation selected a service other than the fixed coordinator.");

            CoordinatorServiceProcessProof? proof = null;
            ContractError? refusal = null;
            try { proof = CoordinatorServiceProcessProof.Observe(); }
            catch (ContractError error) { refusal = error; }

            if (observation.State is "absent" or "stopped")
            {
                Require(proof is null && refusal is not null,
                    "An absent or stopped service produced a process proof.");
                Require(refusal!.Code is "OwnerRecoveryRequired" or "HostAuthorityUnavailable",
                    "An absent or stopped service did not produce an explicit unavailable/refusal result.");
                evidence["result"] = "proof-unavailable";
                evidence["refusalCode"] = refusal.Code;
            }
            else if (observation.State == "running")
            {
                Require(observation.ProcessId is > 0, "SCM reported running without a process ID.");
                if (proof is not null)
                {
                    using (proof)
                    {
                        var expectedServiceSid = AuthorityPlanning.ServiceSid(CoordinatorServiceInspection.ServiceName);
                        Require(proof.ServiceObservation.ServiceName == CoordinatorServiceInspection.ServiceName &&
                            proof.ServiceObservation.ProcessId == observation.ProcessId,
                            "Proof was not bound to the actual fixed SCM process.");
                        Require(proof.ServiceSid == expectedServiceSid && proof.ProcessEvidence.UserSid == expectedServiceSid,
                            "The service SID was conflated with a caller-selected user identity.");
                        proof.VerifyStillValid();
                        evidence["result"] = "fixed-running-service-proved";
                        evidence["serviceSid"] = proof.ServiceSid;
                        evidence["processId"] = proof.ProcessEvidence.Identity.Pid;
                    }
                }
                else
                {
                    Require(refusal is not null, "A running service produced neither proof nor an explicit refusal.");
                    evidence["result"] = "running-service-refused";
                    evidence["refusalCode"] = refusal!.Code;
                }
            }
            else
            {
                Require(proof is null && refusal is not null,
                    "An unavailable or unstable SCM observation produced a process proof.");
                evidence["result"] = "unstable-service-refused";
                evidence["refusalCode"] = refusal!.Code;
            }

            var after = Directory.Exists(scratch) ? Directory.GetFileSystemEntries(scratch).Order(StringComparer.Ordinal).ToArray() : [];
            Require(before.SequenceEqual(after), "The fixed SCM/process proof probe changed scratch files.");
            evidence["serviceName"] = observation.ServiceName;
            evidence["serviceState"] = observation.State;
            evidence["alternateServiceOrPathAccepted"] = false;
            evidence["machineMutationAttempted"] = false;
        });
        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?>();
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Refuse(Action action)
    {
        try { action(); }
        catch (ContractError error) when (error.Code == "OwnerRecoveryRequired") { return; }
        throw new InvalidOperationException("An unbound service executable manifest was accepted.");
    }
}
