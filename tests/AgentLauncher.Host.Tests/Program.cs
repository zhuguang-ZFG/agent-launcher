using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Executors;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Terminals;
using AgentLauncher.Host.Transport;
using AgentLauncher.Windows;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Tests;

internal static class Program
{
    // Exact Windows x64 Node executable pinned in runtime/dependencies.json.
    private const string ExpectedNodeSha256 = "63c259c81e5d472b5f11c8d506070130cb04a1ecf84b80377a34ed6ec9048088";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static int Main(string[] args)
    {
        if (args is ["--external-root-process-host-child", var hostState])
            return ExternalRootProcessChecks.RunHostChild(hostState);
        if (args is ["--external-root-process-peer-child", var peerState])
            return ExternalRootProcessChecks.RunPeerChild(peerState);
        if (args is ["--external-root-process-marker-child", var markerPath])
            return ExternalRootProcessChecks.RunMarkerChild(markerPath);
        if (args is ["--user-workspace-host-child", var userHostState])
            return UserWorkspaceBootstrapChecks.RunHostChild(userHostState);
        if (args is ["--user-workspace-peer-child", var userPeerState])
            return UserWorkspaceBootstrapChecks.RunPeerChild(userPeerState);
        if (args is ["--root-drain-recovery-child", "--scratch", var recoveryScratch, "--schemas", var recoverySchemas,
            "--node", var recoveryNode])
            return RootDrainControlChecks.RunRecoveryChild(ValidateScratch(recoveryScratch), recoverySchemas, recoveryNode);
        if (args is ["--credential-service-checks", "--scratch", var credentialScratch])
        {
            var credentialChecks = HostCredentialServiceChecks.Run(ValidateScratch(credentialScratch));
            var credentialFailures = credentialChecks.Count(check => !check.Passed);
            var credentialNames = credentialChecks.Select(check => check.Name).ToHashSet(StringComparer.Ordinal);
            var credentialExitCode = credentialFailures == 0 &&
                credentialChecks.Count == HostCredentialServiceChecks.RequiredNames.Length &&
                credentialNames.SetEquals(HostCredentialServiceChecks.RequiredNames) ? 0 : 1;
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, total = credentialChecks.Count,
                passed = credentialChecks.Count - credentialFailures, failed = credentialFailures, skipped = 0,
                setupError = (string?)null, exitCode = credentialExitCode, checks = credentialChecks }, Json));
            return credentialExitCode;
        }
        if (args is ["--root-drain-checks", "--scratch", var drainScratch, "--schemas", var drainSchemas,
            "--node", var drainNode, "--workspace-runtime", var drainRuntime, "--manifest-digest", var drainManifest])
            return RunRootDrainChecks(drainScratch, drainSchemas, drainNode, drainRuntime, drainManifest);
        if (args is ["--user-workspace-checks", "--scratch", var userWorkspaceScratch, "--schemas", var userWorkspaceSchemas,
            "--node", var userWorkspaceNode, "--workspace-runtime", var userWorkspaceRuntime, "--manifest-digest", var userWorkspaceManifest])
        {
            var scratch = ValidateScratch(userWorkspaceScratch);
            Require(Path.IsPathFullyQualified(userWorkspaceNode) && File.Exists(userWorkspaceNode),
                "Node must be an existing absolute executable path.");
            using (var executable = File.OpenRead(userWorkspaceNode))
                Require(Convert.ToHexString(SHA256.HashData(executable)).ToLowerInvariant() == ExpectedNodeSha256,
                    "The supplied Node executable does not match the repository pin.");
            var checks = UserWorkspaceBootstrapChecks.Run(scratch, userWorkspaceSchemas, userWorkspaceNode,
                userWorkspaceRuntime, userWorkspaceManifest);
            var failures = checks.Count(check => !check.Passed);
            var userWorkspaceExitCode = failures == 0 && checks.Count > 0 ? 0 : 1;
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, total = checks.Count,
                passed = checks.Count - failures, failed = failures, skipped = 0, setupError = (string?)null,
                exitCode = userWorkspaceExitCode, checks }, Json));
            return userWorkspaceExitCode;
        }
        if (args is ["--root-drain-query-child", "--coordination-store", var queryStore, "--operation-id", var queryOperation,
            "--product-version", var queryVersion])
        {
            try
            {
                var result = RootDrainStatus.ObserveAtHost(queryStore, queryOperation, ContractRegistry.LoadEmbedded(), queryVersion);
                Console.WriteLine(JsonSerializer.Serialize(result, AuthorityJson.Options));
                return result.ExitCode;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Console.Error.WriteLine(error is ContractError contract ? contract.Code : error.GetType().Name + ": " + error.Message);
                return 1;
            }
        }
        if (args is ["--root-drain-checks", "--check", var selectedDrainCheck, "--scratch", var selectedDrainScratch,
            "--schemas", var selectedDrainSchemas, "--node", var selectedDrainNode, "--workspace-runtime", var selectedDrainRuntime,
            "--manifest-digest", var selectedDrainManifest])
            return RunRootDrainChecks(selectedDrainScratch, selectedDrainSchemas, selectedDrainNode, selectedDrainRuntime,
                selectedDrainManifest, selectedDrainCheck);
        if (args is ["--provisioning-apply-checks", "--scratch", var applyScratch, "--schemas", var applySchemas])
        {
            var checks = ProvisioningApplyChecks.Run(ValidateScratch(applyScratch), applySchemas);
            var failures = checks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { total = checks.Count, failed = failures, checks }, Json));
            return failures == 0 && checks.Count > 0 ? 0 : 1;
        }
        if (args is ["--planning-checks"])
        {
            var planningChecks = AuthorityPlanningChecks.Run();
            var planningFailures = planningChecks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, total = planningChecks.Count,
                passed = planningChecks.Count - planningFailures, failed = planningFailures, skipped = 0,
                setupError = (string?)null, exitCode = planningFailures == 0 && planningChecks.Count > 0 ? 0 : 1,
                checks = planningChecks }, Json));
            return planningFailures == 0 && planningChecks.Count > 0 ? 0 : 1;
        }
        if (args is ["--discovery-checks", "--schemas", var discoverySchemas])
        {
            var discoveryChecks = AuthorityDiscoveryChecks.Run(discoverySchemas);
            var discoveryFailures = discoveryChecks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, total = discoveryChecks.Count,
                passed = discoveryChecks.Count - discoveryFailures, failed = discoveryFailures, skipped = 0,
                setupError = (string?)null, exitCode = discoveryFailures == 0 && discoveryChecks.Count > 0 ? 0 : 1,
                checks = discoveryChecks }, Json));
            return discoveryFailures == 0 && discoveryChecks.Count > 0 ? 0 : 1;
        }
        if (args is ["--linux-executor-bridge-checks", "--schemas", var bridgeSchemas])
        {
            var bridgeChecks = LinuxExecutorBridgeChecks.Run(bridgeSchemas);
            var bridgeFailures = bridgeChecks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, total = bridgeChecks.Count,
                passed = bridgeChecks.Count - bridgeFailures, failed = bridgeFailures, skipped = 0,
                setupError = (string?)null, exitCode = bridgeFailures == 0 && bridgeChecks.Count > 0 ? 0 : 1,
                checks = bridgeChecks }, Json));
            return bridgeFailures == 0 && bridgeChecks.Count > 0 ? 0 : 1;
        }
        if (args is ["--command-boundary-checks"])
        {
            var checks = HostCommandBoundaryChecks.Run();
            var failures = checks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { total = checks.Count, failed = failures, checks }, Json));
            return failures == 0 && checks.Count > 0 ? 0 : 1;
        }
        if (args is ["--process-proof-checks", "--scratch", var proofScratch])
        {
            var checks = CoordinatorServiceProcessProofChecks.Run(ValidateScratch(proofScratch));
            var failures = checks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { total = checks.Count, failed = failures, checks }, Json));
            return failures == 0 && checks.Count > 0 ? 0 : 1;
        }
        if (args is ["--coordinator-service-checks", "--scratch", var serviceScratch, "--schemas", var serviceSchemas])
        {
            var scratch = ValidateScratch(serviceScratch);
            var checks = CoordinatorServiceRuntimeChecks.Run(serviceSchemas)
                .Concat(CoordinatorServiceDispatcherChecks.Run(scratch))
                .Concat(AuthorityStatusChecks.Run(scratch, serviceSchemas))
                .Concat(AuthorityDiscoveryChecks.Run(serviceSchemas))
                .Concat(FixedProvisioningCreationChecks.Run(scratch, serviceSchemas)).ToArray();
            var failures = checks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { total = checks.Length, failed = failures, checks }, Json));
            return failures == 0 && checks.Length > 0 ? 0 : 1;
        }
        if (args is ["--coordinator-runtime-checks", "--schemas", var runtimeSchemas])
        {
            var checks = CoordinatorServiceRuntimeChecks.Run(runtimeSchemas);
            var failures = checks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { total = checks.Count, failed = failures, checks }, Json));
            return failures == 0 && checks.Count > 0 ? 0 : 1;
        }
        if (args is ["--coordinator-scm-writer-checks", "--scratch", var scmScratch])
        {
            var scmChecks = CoordinatorServiceScmWriterChecks.Run(ValidateScratch(scmScratch));
            var failures = scmChecks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, total = scmChecks.Count,
                passed = scmChecks.Count - failures, failed = failures, skipped = 0, setupError = (string?)null,
                exitCode = failures == 0 && scmChecks.Count > 0 ? 0 : 1, checks = scmChecks }, Json));
            return failures == 0 && scmChecks.Count > 0 ? 0 : 1;
        }
        if (args is ["--provisioning-payload-checks", "--scratch", var payloadScratch])
        {
            var payloadChecks = ProvisioningPayloadStagerChecks.Run(ValidateScratch(payloadScratch));
            var failures = payloadChecks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, total = payloadChecks.Count,
                passed = payloadChecks.Count - failures, failed = failures, skipped = 0, setupError = (string?)null,
                exitCode = failures == 0 && payloadChecks.Count > 0 ? 0 : 1, checks = payloadChecks }, Json));
            return failures == 0 && payloadChecks.Count > 0 ? 0 : 1;
        }
        if (args.Length > 0 && args[0] == "--provisioning-child") return AuthorityProvisioningChecks.RunChild(args[1..]);
        if (args is ["--root-admission-checks", "--scratch", var rootAdmissionScratch, "--schemas", var rootAdmissionSchemas])
        {
            var scratch = ValidateScratch(rootAdmissionScratch);
            var admissionChecks = RootAdmissionChecks.Run(scratch, rootAdmissionSchemas)
                .Concat(ExternalRootProcessChecks.Run(scratch, rootAdmissionSchemas)).ToArray();
            var admissionFailures = admissionChecks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, total = admissionChecks.Length,
                passed = admissionChecks.Length - admissionFailures, failed = admissionFailures, skipped = 0,
                setupError = (string?)null, exitCode = admissionFailures == 0 && admissionChecks.Length > 0 ? 0 : 1,
                checks = admissionChecks }, Json));
            return admissionFailures == 0 && admissionChecks.Length > 0 ? 0 : 1;
        }
        if (args is ["--root-claim-checks", "--scratch", var claimScratch, "--schemas", var claimSchemas])
        {
            var claimChecks = AuthorityRootClaimChecks.Run(ValidateScratch(claimScratch), claimSchemas);
            var claimFailures = claimChecks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, total = claimChecks.Count,
                passed = claimChecks.Count - claimFailures, failed = claimFailures, skipped = 0,
                setupError = (string?)null, exitCode = claimFailures == 0 && claimChecks.Count > 0 ? 0 : 1,
                checks = claimChecks }, Json));
            return claimFailures == 0 && claimChecks.Count > 0 ? 0 : 1;
        }
        if (args is ["--provisioning-checks", "--scratch", var provisioningScratch, "--schemas", var provisioningSchemas])
        {
            var provisioningChecks = AuthorityProvisioningChecks.Run(ValidateScratch(provisioningScratch), provisioningSchemas)
                .Concat(BootstrapProvisioningChecks.Run(ValidateScratch(provisioningScratch))).ToList();
            var provisioningFailures = provisioningChecks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, total = provisioningChecks.Count,
                passed = provisioningChecks.Count - provisioningFailures, failed = provisioningFailures, skipped = 0, setupError = (string?)null,
                exitCode = provisioningFailures == 0 && provisioningChecks.Count > 0 ? 0 : 1, checks = provisioningChecks }, Json));
            return provisioningFailures == 0 && provisioningChecks.Count > 0 ? 0 : 1;
        }
        if (args is ["--provisioning-store-checks", "--scratch", var storeScratch])
        {
            var storeChecks = ProvisioningStoreCreatorChecks.Run(ValidateScratch(storeScratch));
            var storeFailures = storeChecks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, total = storeChecks.Count,
                passed = storeChecks.Count - storeFailures, failed = storeFailures, skipped = 0, setupError = (string?)null,
                exitCode = storeFailures == 0 && storeChecks.Count > 0 ? 0 : 1, checks = storeChecks }, Json));
            return storeFailures == 0 && storeChecks.Count > 0 ? 0 : 1;
        }
        if (args is ["--authority-plan-checks", "--scratch", var planScratch])
        {
            var scratch = ValidateScratch(planScratch);
            var checks = AuthorityPathObservationChecks.Run(scratch)
                .Concat(CoordinatorServiceInspectionChecks.Run(scratch))
                .Concat(CoordinatorPayloadInspectionChecks.Run(scratch))
                .Concat(AuthorityPlanningChecks.Run()).ToArray();
            var planFailures = checks.Count(check => !check.Passed);
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, total = checks.Length,
                passed = checks.Length - planFailures, failed = planFailures, skipped = 0, setupError = (string?)null,
                exitCode = planFailures == 0 && checks.Length > 0 ? 0 : 1, checks }, Json));
            return planFailures == 0 && checks.Length > 0 ? 0 : 1;
        }
        if (args.Length > 0 && args[0] == "--ownership-child") return OwnershipChecks.RunChild(args[1..]);
        if (args is ["--pty-child", var ptyScratch, var ptyId] && Guid.TryParseExact(ptyId, "N", out var ptyFixtureId))
            return RunPtyChild(ValidateScratch(ptyScratch), ptyFixtureId);
        if (args is ["--pty-child-count", var countScratch, var countId] && Guid.TryParseExact(countId, "N", out var countFixtureId))
            return RunPtyChild(ValidateScratch(countScratch), countFixtureId, verifyNext: true);
        var crashChildMode = args.Length is 6 or 7 && args[4] is "--crash-child" or "--terminal-crash-child";
        var ownershipMode = args.Length == 13 && args[4] == "--schemas" && args[6] == "--workspace-runtime" &&
            args[8] == "--workspace-fixture" && args[11] == "--legacy-worker";
        var cases = new List<CaseResult>();
        string? node = null;
        string? nodeDigest = null;
        string? runDirectory = null;
        string? setupError = null;
        try
        {
            Require(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Windows x64 is required.");
            Require((args.Length == 4 || crashChildMode || ownershipMode) && args[0] == "--node" && args[2] == "--scratch",
                "Usage: --node <absolute pinned Node> --scratch <existing isolated TEMP directory>.");
            node = args[1];
            Require(Path.IsPathFullyQualified(node) && File.Exists(node), "Node must be an existing absolute executable path.");
            using (var executable = File.OpenRead(node))
                nodeDigest = Convert.ToHexString(SHA256.HashData(executable)).ToLowerInvariant();
            Require(nodeDigest == ExpectedNodeSha256, "The supplied Node executable does not match the repository pin.");
            var scratch = ValidateScratch(args[3]);
            runDirectory = Path.Combine(scratch, "host-process-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(runDirectory);
            if (crashChildMode) return RunCrashChild(node, nodeDigest, scratch, runDirectory, args[5], args.Length == 7 ? args[6] : null,
                terminalMode: args[4] == "--terminal-crash-child");

            Run("F06 step2 prepare keeps Node suspended inside every supplied Job", evidence =>
            {
                using var fixture = new Fixture(node, nodeDigest, runDirectory);
                var child = fixture.Prepare();
                Require(!child.HasResumed, "Prepare resumed the child.");
                AssertNoMarker(fixture.Marker);
                fixture.RecordIdentity(child, evidence);
                foreach (var job in fixture.Jobs)
                    Require(job.Members().SequenceEqual(new[] { child.ProcessId }), "Suspended child does not exclusively belong to the supplied Job.");
                child.AbortBeforeResume();
                fixture.RequireDrained();
                AssertNoMarker(fixture.Marker);
                evidence["effects"] = 0;
            });

            Run("F06 step2 Resume preserves Unicode argv and cwd and is single use", evidence =>
            {
                using var fixture = new Fixture(node, nodeDigest, runDirectory);
                string[] payload = ["", "芯舟 参数", "space here", "quote\"inside", "trailing\\", "\\\"mixed", "emoji 🚀"];
                var child = fixture.Prepare(payload: payload);
                child.Resume();
                Require(child.HasResumed, "Successful Resume was not recorded.");
                using var observed = fixture.WaitForMarker();
                Require(observed.RootElement.GetProperty("argv").EnumerateArray().Select(value => value.GetString()).SequenceEqual(payload),
                    "Node received altered argument values.");
                var observedCwd = PhysicalDirectory.Resolve(observed.RootElement.GetProperty("cwd").GetString()!);
                Require(observedCwd.Key == PhysicalDirectory.Resolve(fixture.Directory).Key, "Node ran in another directory.");
                ExpectFailure(child.Resume, "A second Resume must reject.");
                Require(File.ReadAllLines(fixture.CountFile).Length == 1, "The fixture side effect occurred more than once.");
                fixture.RecordIdentity(child, evidence);
                evidence["argv"] = payload;
                evidence["effects"] = 1;
            });

            Run("F06 step2 AbortBeforeResume has zero effects and rejects later Resume", evidence =>
            {
                using var fixture = new Fixture(node, nodeDigest, runDirectory);
                var child = fixture.Prepare();
                fixture.RecordIdentity(child, evidence);
                child.AbortBeforeResume();
                fixture.RequireDrained();
                ExpectFailure(child.Resume, "An aborted child must never resume.");
                AssertNoMarker(fixture.Marker);
                Require(!File.Exists(fixture.CountFile), "Aborted child executed its counter effect.");
                evidence["effects"] = 0;
            });

            Run("F06 step2 Dispose before Resume aborts only the suspended fixture", evidence =>
            {
                using var fixture = new Fixture(node, nodeDigest, runDirectory);
                var child = fixture.Prepare();
                fixture.RecordIdentity(child, evidence);
                child.Dispose();
                fixture.RequireDrained();
                ExpectFailure(child.Resume, "Disposed child must never resume.");
                AssertNoMarker(fixture.Marker);
                Require(!File.Exists(fixture.CountFile), "Disposed suspended child executed its counter effect.");
                evidence["effects"] = 0;
            });

            Run("F06 step2 mismatched executable digest refuses process creation", evidence =>
            {
                using var fixture = new Fixture(node, nodeDigest, runDirectory);
                ExpectFailure(() => fixture.Prepare(digest: "0".PadLeft(64, '0')), "A mismatched executable digest must reject.");
                fixture.RequireDrained();
                AssertNoMarker(fixture.Marker);
                evidence["effects"] = 0;
                evidence["members"] = fixture.Jobs.Select(job => job.Members()).ToArray();
            });

            Run("F06 step2 missing Jobs and relative launch paths refuse execution", evidence =>
            {
                using var fixture = new Fixture(node, nodeDigest, runDirectory);
                ExpectFailure(() => fixture.Prepare(jobs: []), "An empty Job chain must reject.");
                ExpectFailure(() => fixture.Prepare(executable: Path.GetFileName(node)), "A relative executable must reject.");
                ExpectFailure(() => fixture.Prepare(cwd: "."), "A relative working directory must reject.");
                fixture.RequireDrained();
                AssertNoMarker(fixture.Marker);
                evidence["effects"] = 0;
            });

            Run("F06 step2 losing a supplied Job before Resume aborts the suspended child", evidence =>
            {
                using var fixture = new Fixture(node, nodeDigest, runDirectory);
                var child = fixture.Prepare();
                fixture.RecordIdentity(child, evidence);
                // Keep the Job object alive so kill-on-close cannot mask a missed handle precondition.
                using var retainedJob = fixture.RetainJobObject(fixture.Jobs.Count - 1);
                fixture.Jobs[^1].Dispose();
                using var suspended = Process.GetProcessById(child.ProcessId);
                Require(!suspended.HasExited && suspended.StartTime.ToUniversalTime().ToFileTimeUtc() == child.CreationTime,
                    "Closing the supplied wrapper must leave the suspended child alive for this precondition test.");
                evidence["retainedJobMembersBeforeResume"] = retainedJob.Members();
                ExpectFailure(child.Resume, "Resume must reject a lost supplied Job handle.");
                fixture.RequireDrained();
                AssertNoMarker(fixture.Marker);
                Require(!File.Exists(fixture.CountFile), "A failed Resume precondition allowed child effects.");
                evidence["effects"] = 0;
                evidence["remainingRootMembers"] = fixture.Jobs[0].Members();
            });

            Run("F06 step2 AbortBeforeResume cannot stop an already resumed child", evidence =>
            {
                using var fixture = new Fixture(node, nodeDigest, runDirectory);
                var child = fixture.Prepare();
                child.Resume();
                using var marker = fixture.WaitForMarker();
                ExpectFailure(child.AbortBeforeResume, "AbortBeforeResume must reject after Resume.");
                fixture.RecordIdentity(child, evidence);
                Require(fixture.Jobs.All(job => job.Members().Contains(child.ProcessId)), "AbortBeforeResume stopped a running child.");
                evidence["effects"] = File.ReadAllLines(fixture.CountFile).Length;
            });

            Run("F06 step2 Dispose after Resume leaves the owned process running", evidence =>
            {
                using var fixture = new Fixture(node, nodeDigest, runDirectory);
                var child = fixture.Prepare();
                child.Resume();
                using var marker = fixture.WaitForMarker();
                var pid = child.ProcessId;
                var createdAt = child.CreationTime;
                child.Dispose();
                using var process = Process.GetProcessById(pid);
                Require(!process.HasExited && process.StartTime.ToUniversalTime().ToFileTimeUtc() == createdAt,
                    "Disposing the resumed wrapper stopped or replaced the process.");
                Require(fixture.Jobs.All(job => job.Members().Contains(pid)), "Resumed process lost Job ownership.");
                evidence["pid"] = pid;
                evidence["creationTime"] = createdAt;
                evidence["membersAfterWrapperDispose"] = fixture.Jobs.Select(job => job.Members()).ToArray();
            });

            Run("F06 step2 stopping one Job drains its descendants and preserves another tree", evidence =>
            {
                using var first = new Fixture(node, nodeDigest, runDirectory);
                using var second = new Fixture(node, nodeDigest, runDirectory);
                var firstChild = first.Prepare(mode: "tree");
                var secondChild = second.Prepare(mode: "tree");
                firstChild.Resume();
                secondChild.Resume();
                using var firstMarker = first.WaitForMarker();
                using var secondMarker = second.WaitForMarker();
                var firstDescendant = first.WaitForDescendant();
                var secondDescendant = second.WaitForDescendant();
                Require(first.Jobs.All(job => job.Members().Contains(firstDescendant)), "First descendant escaped its Job chain.");
                Require(second.Jobs.All(job => job.Members().Contains(secondDescendant)), "Second descendant escaped its Job chain.");
                evidence["firstBeforeStop"] = first.Jobs.Select(job => job.Members()).ToArray();
                evidence["secondBeforeStop"] = second.Jobs.Select(job => job.Members()).ToArray();
                first.StopOwnedTree();
                first.RequireDrained();
                using var survivor = Process.GetProcessById(secondChild.ProcessId);
                Require(!survivor.HasExited && survivor.StartTime.ToUniversalTime().ToFileTimeUtc() == secondChild.CreationTime,
                    "Stopping the first Job affected the other fixture owner.");
                Require(second.Jobs.All(job => job.Members().Contains(secondChild.ProcessId) && job.Members().Contains(secondDescendant)),
                    "Stopping the first Job affected the second process tree.");
                evidence["firstAfterStop"] = first.Jobs.Select(job => job.Members()).ToArray();
                evidence["secondAfterFirstStop"] = second.Jobs.Select(job => job.Members()).ToArray();
                evidence["effects"] = new[] { File.ReadAllLines(first.CountFile).Length, File.ReadAllLines(second.CountFile).Length };
            });

            Run("F06 step2 harness crash drains Node descendants and preserves another tree", evidence => CrashTree(evidence, null));
            if (ownershipMode)
            {
                Run("F06 Host crash drains the registered Node tree without releasing durable claims", evidence => CrashTree(evidence, args[5]));
                Run("F06 Host crash drains the ConPTY tree including a detached descendant", evidence => CrashTree(evidence, args[5], terminalMode: true));
            }

            void CrashTree(Dictionary<string, object?> evidence, string? schemas, bool terminalMode = false)
            {
                using var outer = new Fixture(node, nodeDigest, runDirectory);
                using var survivor = new Fixture(node, nodeDigest, runDirectory);
                var survivorChild = survivor.Prepare(mode: "tree");
                survivorChild.Resume();
                using var survivorMarker = survivor.WaitForMarker();
                var survivorDescendant = survivor.WaitForDescendant();
                using var survivorProcess = Process.GetProcessById(survivorChild.ProcessId);
                using var survivorDescendantProcess = Process.GetProcessById(survivorDescendant);
                var survivorDescendantCreatedAt = survivorDescendantProcess.StartTime.ToUniversalTime().ToFileTimeUtc();

                var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The current harness executable is unknown.");
                string executableDigest;
                using (var executableFile = File.OpenRead(executable))
                    executableDigest = Convert.ToHexString(SHA256.HashData(executableFile)).ToLowerInvariant();
                var command = new CommandSpec(executable,
                    [typeof(Program).Assembly.Location, "--node", node, "--scratch", scratch,
                        terminalMode ? "--terminal-crash-child" : "--crash-child", outer.Directory,
                        .. (schemas is null ? Array.Empty<string>() : new[] { schemas })], "exe");
                var harness = outer.PrepareCommand(command, executableDigest);
                using var harnessProcess = Process.GetProcessById(harness.ProcessId);
                Require(harnessProcess.StartTime.ToUniversalTime().ToFileTimeUtc() == harness.CreationTime,
                    "The child harness identity differs from the suspended process.");
                _ = harnessProcess.Handle;
                harness.Resume();

                var readyFile = Path.Combine(outer.Directory, "crash-ready.json");
                WaitUntil(() => File.Exists(readyFile) || harnessProcess.HasExited, "Child harness did not publish crash readiness.");
                Require(File.Exists(readyFile), "Child harness exited before publishing crash readiness.");
                using var ready = JsonDocument.Parse(File.ReadAllBytes(readyFile));
                var rootPid = ready.RootElement.GetProperty("nodePid").GetInt32();
                var descendantPid = ready.RootElement.GetProperty("descendantPid").GetInt32();
                Require(ready.RootElement.GetProperty("harnessPid").GetInt32() == harness.ProcessId,
                    "Crash evidence belongs to a different harness.");
                using var rootProcess = Process.GetProcessById(rootPid);
                using var descendantProcess = Process.GetProcessById(descendantPid);
                _ = rootProcess.Handle;
                _ = descendantProcess.Handle;
                Require(rootProcess.StartTime.ToUniversalTime().ToFileTimeUtc() == ready.RootElement.GetProperty("nodeCreationTime").GetInt64(),
                    "Crash fixture Node identity differs from the ready evidence.");
                Require(descendantProcess.StartTime.ToUniversalTime().ToFileTimeUtc() == ready.RootElement.GetProperty("descendantCreationTime").GetInt64(),
                    "Crash fixture descendant identity differs from the ready evidence.");
                Require(outer.Jobs.All(job => new[] { harness.ProcessId, rootPid, descendantPid }.All(job.Members().Contains)),
                    "The outer fixture Job does not own the complete crash tree.");
                evidence["crashReady"] = ready.RootElement.Clone();
                evidence["outerMembersBeforeCrash"] = outer.Jobs.Select(job => job.Members()).ToArray();
                var coordinator = Path.Combine(outer.Directory, "coordinator");
                var record = Path.Combine(coordinator, ".chipdeck-authority.json");
                var rootRecord = Path.Combine(outer.Directory, "owned-root", ".chipdeck-owner.json");
                var prior = schemas is null ? null : File.ReadAllBytes(record);
                var priorRoot = schemas is null ? null : File.ReadAllBytes(rootRecord);
                File.WriteAllText(Path.Combine(outer.Directory, "crash-release"), "exit", new UTF8Encoding(false));
                Require(harnessProcess.WaitForExit((int)Deadline.TotalMilliseconds), "Child harness did not exit within the deadline.");
                Require(harnessProcess.ExitCode == 77, "Child harness did not exit through the forced crash path.");
                if (terminalMode)
                    Require(descendantProcess.WaitForExit((int)Deadline.TotalMilliseconds), "A detached terminal descendant survived Host exit.");
                // No explicit termination precedes this assertion: child process handle closure must drain the inner Jobs.
                outer.RequireDrained();
                Require(rootProcess.WaitForExit((int)Deadline.TotalMilliseconds) && descendantProcess.WaitForExit((int)Deadline.TotalMilliseconds),
                    "Node or its descendant survived the child harness crash.");
                Require(!survivorProcess.HasExited && survivorProcess.StartTime.ToUniversalTime().ToFileTimeUtc() == survivorChild.CreationTime,
                    "Child harness crash affected the independent fixture owner.");
                Require(!survivorDescendantProcess.HasExited && survivorDescendantProcess.StartTime.ToUniversalTime().ToFileTimeUtc() == survivorDescendantCreatedAt,
                    "Child harness crash affected the independent descendant.");
                Require(survivor.Jobs.All(job => job.Members().Contains(survivorChild.ProcessId) && job.Members().Contains(survivorDescendant)),
                    "Child harness crash affected the independent process tree.");
                evidence["harnessExitCode"] = harnessProcess.ExitCode;
                evidence["outerMembersAfterCrash"] = outer.Jobs.Select(job => job.Members()).ToArray();
                evidence["survivorMembersAfterCrash"] = survivor.Jobs.Select(job => job.Members()).ToArray();
                if (schemas is not null)
                {
                    using var committed = JsonDocument.Parse(prior!);
                    if (!terminalMode)
                    {
                        var durable = committed.RootElement.GetProperty("processClaims").EnumerateArray().Single();
                        var hold = committed.RootElement.GetProperty("resourceClaims").EnumerateArray().Single();
                        Require(durable.GetProperty("state").GetString() == "registered" && hold.GetProperty("state").GetString() == "held" &&
                            durable.GetProperty("process").GetProperty("identity").GetProperty("pid").GetInt32() == rootPid &&
                            durable.GetProperty("executionResourceClaimIds")[0].GetString() == hold.GetProperty("claimId").GetString(),
                            "The crashed tree and its held slot were not registered together.");
                        evidence["retainedProcessState"] = durable.GetProperty("state").GetString();
                        evidence["retainedSlotState"] = hold.GetProperty("state").GetString();
                    }
                    else
                    {
                        var held = committed.RootElement.GetProperty("resourceClaims").EnumerateArray().Single();
                        var recorded = committed.RootElement.GetProperty("processClaims").EnumerateArray().ToArray();
                        Require(recorded.Length == 1, "Host did not durably register its terminal tree.");
                        var durable = recorded[0];
                        var target = durable.GetProperty("terminal").Deserialize<TerminalTarget>(Json);
                        Require(target is not null && target == ready.RootElement.GetProperty("terminalTarget").Deserialize<TerminalTarget>(Json) &&
                            target.ProcessClaimId == durable.GetProperty("claimId").GetString() &&
                            durable.GetProperty("process").GetProperty("identity").GetProperty("pid").GetInt32() == rootPid &&
                            durable.GetProperty("state").GetString() == "registered" && held.GetProperty("state").GetString() == "held" &&
                            durable.GetProperty("executionResourceClaimIds")[0].GetString() == held.GetProperty("claimId").GetString(),
                            "Terminal crash did not retain the original target, process, and slot.");
                        evidence["retainedTerminalClaim"] = durable.Clone();
                    }
                    try
                    {
                        using var reopened = HostAuthority.Open(coordinator, ContractRegistry.Load(schemas), "0.1.0-alpha.1");
                        throw new InvalidOperationException("Host crash allowed takeover without reconciliation.");
                    }
                    catch (ContractError error) when (error.Code == "OwnerRecoveryRequired") { }
                    Require(File.ReadAllBytes(record).AsSpan().SequenceEqual(prior) && File.ReadAllBytes(rootRecord).AsSpan().SequenceEqual(priorRoot),
                        "Crash recovery changed the ownership or resource record.");
                }
            }
            if (ownershipMode)
            {
                Run("F06 ConPTY launch retains suspended Job custody and carries real UTF-8 terminal I/O", evidence =>
                {
                    var registry = ContractRegistry.Load(args[5]);
                    using var authority = HostAuthority.Open(Directory.CreateDirectory(Path.Combine(runDirectory, "pty-authority")).FullName,
                        registry, "0.1.0-alpha.1");
                    var owner = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(runDirectory, "pty-root")).FullName);
                    var writer = new WriterLease(Guid.NewGuid().ToString("D"), 1, Guid.NewGuid().ToString("D"));
                    using var fixture = new Fixture(node, nodeDigest, runDirectory);
                    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The current harness executable is unknown.");
                    using var image = File.OpenRead(executable);
                    var digest = Convert.ToHexStringLower(SHA256.HashData(image));
                    var fixtureId = Guid.NewGuid();
                    var childMarker = PtyMarker(scratch, fixtureId);
                    var command = new CommandSpec(executable, [typeof(Program).Assembly.Location, "--pty-child", scratch, fixtureId.ToString("N")], "exe");
                    using (var nativeTerminal = ConPtyHost.CreateWithCountedInput(80, 24))
                    using (var suspended = HostedProcess.Prepare(command, fixture.Directory, fixture.Jobs, digest, nativeTerminal))
                    {
                        ExpectFailure(suspended.Resume, "The raw terminal primitive must not resume without its registered session.");
                        try
                        {
                            using var forbidden = HostedProcess.Prepare(command, fixture.Directory, fixture.Jobs, digest, nativeTerminal);
                            throw new InvalidOperationException("A second process acquired the first terminal's input and output.");
                        }
                        catch (InvalidOperationException error) when (error.Message == "A managed pseudoconsole already owns a process tree.") { }
                        Require(fixture.Jobs.All(job => job.Members().SequenceEqual([suspended.ProcessId])),
                            "Refusing pseudoconsole reuse changed the owned Job members.");
                    }
                    fixture.RequireDrained();
                    var terminalId = Guid.NewGuid().ToString("D");
                    var launchId = Guid.NewGuid().ToString("D");
                    var slot = authority.HoldResources(owner.Binding, launchId, true, null).Single();
                    var record = Path.Combine(Path.GetDirectoryName(owner.Descriptor.DataRoot.CanonicalPath)!, "pty-authority", ".chipdeck-authority.json");
                    Refuse(() => Prepare(Guid.NewGuid().ToString("D"), 1), "OperationConflict");
                    fixture.RequireDrained();
                    var session = Prepare(launchId, 1);
                    var target = session.Target;
                    Refuse(() => authority.PrepareTerminal(owner.Binding, Guid.NewGuid().ToString("D"), terminalId, 2, writer,
                        command, fixture.Directory, fixture.Jobs, digest, 80, 24), "TerminalTargetStale");
                    Require(fixture.Jobs.All(job => job.Members().SequenceEqual([session.ProcessId])),
                        "An overlapping terminal generation created an extra child.");
                    CheckClaim("registered", "held");
                    ConPtySession Prepare(string operationId, long generation) => authority.PrepareTerminal(owner.Binding, operationId,
                        terminalId, generation, writer, command, fixture.Directory, fixture.Jobs, digest, 80, 24, [slot.ClaimId]);
                    var read = new byte[1]; // split ANSI and UTF-8 across reads
                    using var captured = new MemoryStream();
                    using var process = Process.GetProcessById(session.ProcessId);
                    _ = process.Handle;
                    AssertNoMarker(childMarker);
                    session.Resume();
                    var ready = ReadUntil("PTY-READY-芯舟");
                    Require(ready.Contains("\x1b[31m", StringComparison.Ordinal), "PTY output lost the ANSI color change.");
                    var resize = new TerminalResizeRequest(target, writer.Id, writer.Epoch, 1, 100, 28);
                    Refuse(() => session.Resize(Guid.NewGuid().ToString("D"), Contracts.ToJson(resize)), "WriterLeaseStale");
                    Refuse(() => session.Resize(writer.ClientId, Contracts.ToJson(resize with { Cols = 1 })), "InvalidInput");
                    session.Resize(writer.ClientId, Contracts.ToJson(resize));
                    Refuse(() => session.Resize(writer.ClientId, Contracts.ToJson(resize with { Cols = 120 })), "ResizeRevisionStale");
                    var (first, firstRequest) = Input(1);
                    Refuse(() => session.WriteCommitted(Guid.NewGuid().ToString("D"), first, firstRequest), "WriterLeaseStale");
                    Refuse(() => session.WriteCommitted(writer.ClientId, first with { ByteLength = 2 }, firstRequest), "OperationConflict");
                    var peer = NativeIdentity.Current();
                    using var server = new AuthorityPipeServer(authority, [peer], new(peer, writer.ClientId, session));
                    Refuse(() => Query(first), "EvidenceIncomplete");
                    var transcript = SendAndDisconnect(first, firstRequest).GetAwaiter().GetResult();
                    var recovered = Query(first);
                    Require(recovered == new TerminalWriteResult("written", 1), "Original pipe write evidence was lost on disconnect.");
                    Refuse(() => Query(first with { ByteLength = 2 }), "OperationConflict");
                    Refuse(() => Query(first with { Target = target with { TerminalGeneration = 2 } }), "TerminalTargetStale");
                    Refuse(() => session.QueryWrite(Guid.NewGuid().ToString("D"), first), "WriterLeaseStale");
                    Refuse(() => session.WriteCommitted(writer.ClientId, first, firstRequest), "InputSequenceMismatch");
                    Refuse(() => AuthorityPipeClient.WriteCommittedAsync(authority.Descriptor, authority.Process, registry, first, firstRequest, Deadline)
                        .GetAwaiter().GetResult(), "InputSequenceMismatch");
                    evidence["disconnectedOperationId"] = first.OperationId;
                    using var neighbor = new Fixture(node, nodeDigest, runDirectory);
                    var survivingChild = neighbor.Prepare(jobs: fixture.Jobs);
                    survivingChild.Resume();
                    using var survivorMarker = neighbor.WaitForMarker();
                    using var survivor = Process.GetProcessById(survivingChild.ProcessId);
                    _ = survivor.Handle;
                    Require(!process.HasExited, "The terminal exited before the stale-close test.");
                    Refuse(() => session.Close(target with { TerminalGeneration = 2 }), "TerminalTargetStale");
                    Require(!process.HasExited, "The stale close stopped the actual terminal.");
                    session.Close(target);
                    CheckClaim("stopped", "released");
                    Require(process.WaitForExit((int)Deadline.TotalMilliseconds), "Close did not stop the original terminal process.");
                    Require(!survivor.HasExited && fixture.Jobs.All(job => job.Members().Contains(survivor.Id)),
                        "Closing the terminal affected an unrelated process in the same ancestor Jobs.");
                    var (second, secondRequest) = Input(2);
                    Require(AuthorityPipeClient.WriteCommittedAsync(authority.Descriptor, authority.Process, registry, second, secondRequest, Deadline)
                        .GetAwaiter().GetResult() == new TerminalWriteResult("rejected", 0),
                        "An already closed input reported a write.");
                    var (third, thirdRequest) = Input(3);
                    authority.BeginRootDrain(owner.Binding);
                    Refuse(() => Query(first), "EvidenceIncomplete");
                    Require(Query(second) == new TerminalWriteResult("rejected", 0), "Drain changed the original zero-byte settlement.");
                    evidence["recoveredPipeWrite"] = recovered;
                    Refuse(() => session.WriteCommitted(writer.ClientId, third, thirdRequest), "ResourceBusy");
                    Refuse(() => session.Resize(writer.ClientId, Contracts.ToJson(resize with { ResizeRevision = 2 })), "ResourceBusy");
                    session.Close(target);
                    evidence["survivorAfterTerminalClose"] = survivor.Id;
                    fixture.StopOwnedTree();
                    evidence["terminalOutput"] = transcript;

                    void CheckClaim(string processState, string resourceState)
                    {
                        using var current = JsonDocument.Parse(File.ReadAllBytes(record));
                        var claim = current.RootElement.GetProperty("processClaims")[0];
                        Require(claim.GetProperty("terminal").Deserialize<TerminalTarget>(Json) == target &&
                            claim.GetProperty("state").GetString() == processState &&
                            current.RootElement.GetProperty("resourceClaims")[0].GetProperty("state").GetString() == resourceState,
                            "Terminal settlement and original slot do not match the owned terminal.");
                    }

                    TerminalWriteResult Query(PendingTerminalWrite reservation) =>
                        AuthorityPipeClient.QueryWriteAsync(authority.Descriptor, authority.Process, registry, reservation, Deadline)
                            .GetAwaiter().GetResult();

                    async Task<string> SendAndDisconnect(PendingTerminalWrite reservation, JsonElement payload)
                    {
                        using var deadline = new CancellationTokenSource(Deadline);
                        using var pipe = new NamedPipeClientStream(".", authority.Descriptor.Endpoint, PipeDirection.InOut,
                            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                        await pipe.ConnectAsync(deadline.Token);
                        Require(NativeIdentity.PipePeer(pipe, serverSide: false) == authority.Process, "Unexpected terminal pipe peer.");
                        var request = new TerminalPipeRequest(1, "terminal.write", new string('a', 64), authority.Descriptor.AuthorityId,
                            authority.Descriptor.AuthorityEpoch, reservation, payload);
                        await AuthorityPipeFrame.WriteAsync(pipe, AuthorityJson.Bytes(request), deadline.Token);
                        // The application proves the input happened. Then close without reading any reply.
                        return ReadUntil("PTY-INPUT-ONCE-100x28");
                    }

                    (PendingTerminalWrite, JsonElement) Input(long sequence)
                    {
                        const string payload = "eA==";
                        var hash = Convert.ToHexStringLower(SHA256.HashData("x"u8));
                        return (new(target, writer.Id, writer.Epoch, Guid.NewGuid().ToString("D"), sequence, hash, 1),
                            Contracts.ToJson(new TerminalWriteRequest(target, writer.Id, writer.Epoch, sequence, hash, payload)));
                    }

                    static void Refuse(Action attempt, string code)
                    {
                        try { attempt(); }
                        catch (ContractError error) when (error.Code == code) { return; }
                        throw new InvalidOperationException("Expected terminal refusal: " + code);
                    }

                    string ReadUntil(string marker)
                    {
                        var watch = Stopwatch.StartNew();
                        var expected = Encoding.UTF8.GetBytes(marker);
                        while (watch.Elapsed < Deadline)
                        {
                            if (session.ReadOutput(read, TimeSpan.FromMilliseconds(25), default) == 0) continue;
                            captured.WriteByte(read[0]);
                            var bytes = captured.GetBuffer().AsSpan(0, checked((int)captured.Length));
                            if (bytes.EndsWith(expected)) return Encoding.UTF8.GetString(bytes);
                            Require(bytes.Length < 16 * 1024, "Terminal fixture output exceeded its bound.");
                        }
                        evidence["terminalOutput"] = Encoding.UTF8.GetString(captured.GetBuffer(), 0, checked((int)captured.Length));
                        evidence["childReachedMain"] = File.Exists(childMarker);
                        if (process.HasExited) evidence["childExitCode"] = process.ExitCode;
                        evidence["ptyOutputClosed"] = session.OutputClosed;
                        throw new TimeoutException("Real ConPTY output did not contain " + marker + ".");
                    }
                });
                Run("F06 ConPTY reports a native partial write and freezes the original writer", evidence =>
                {
                    var registry = ContractRegistry.Load(args[5]);
                    using var authority = HostAuthority.Open(Directory.CreateDirectory(Path.Combine(runDirectory, "partial-authority")).FullName,
                        registry, "0.1.0-alpha.1");
                    var owner = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(runDirectory, "partial-root")).FullName).Binding;
                    using var fixture = new Fixture(node, nodeDigest, runDirectory);
                    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The current harness executable is unknown.");
                    using var image = File.OpenRead(executable);
                    var digest = Convert.ToHexStringLower(SHA256.HashData(image));
                    var id = Guid.NewGuid();
                    var command = new CommandSpec(executable, [typeof(Program).Assembly.Location, "--pty-child", scratch, id.ToString("N")], "exe");
                    var writer = new WriterLease(Guid.NewGuid().ToString("D"), 1, Guid.NewGuid().ToString("D"));
                    var session = authority.PrepareTerminal(owner, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), 1,
                        writer, command, fixture.Directory, fixture.Jobs, digest, 80, 24);
                    var target = session.Target;
                    session.Resume();
                    using var captured = new MemoryStream();
                    var chunk = new byte[1024];
                    ReadUntil("PTY-READY-芯舟");
                    var bytes = new byte[256 * 1024];
                    bytes.AsSpan().Fill((byte)'x');
                    var original = CreateWrite(1, bytes);
                    var result = session.WriteCommitted(writer.ClientId, original.Reservation, original.Request);
                    evidence["nativeResult"] = result;
                    Require(result.WriteResult == "partial" && result.WrittenBytes is > 0 && result.WrittenBytes < bytes.Length,
                        "The real nonblocking pipe did not produce a bounded partial write.");
                    ReadUntil("PTY-INPUT-ONCE-80x24");
                    var next = CreateWrite(2, "y"u8.ToArray());
                    try
                    {
                        session.WriteCommitted(writer.ClientId, next.Reservation, next.Request);
                        throw new InvalidOperationException("A partial result did not freeze subsequent input.");
                    }
                    catch (ContractError error) when (error.Code == "TerminalInputFrozen") { }
                    Require(session.QueryWrite(writer.ClientId, original.Reservation) == result &&
                        session.Snapshot(owner).LastInputSequence == 1, "The rejected next input replaced the original partial evidence or sequence.");
                    session.Close(target);
                    evidence["requestedBytes"] = bytes.Length;
                    evidence["operationId"] = original.Reservation.OperationId;

                    (PendingTerminalWrite Reservation, JsonElement Request) CreateWrite(long sequence, byte[] payload)
                    {
                        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
                        return (new(target, writer.Id, writer.Epoch, Guid.NewGuid().ToString("D"), sequence, hash, payload.Length),
                            Contracts.ToJson(new TerminalWriteRequest(target, writer.Id, writer.Epoch, sequence, hash, Convert.ToBase64String(payload))));
                    }

                    void ReadUntil(string marker)
                    {
                        var watch = Stopwatch.StartNew();
                        var expected = Encoding.UTF8.GetBytes(marker);
                        while (watch.Elapsed < Deadline)
                        {
                            var length = session.ReadOutput(chunk, TimeSpan.FromMilliseconds(25), default);
                            if (length == 0) continue;
                            captured.Write(chunk, 0, length);
                            if (captured.GetBuffer().AsSpan(0, checked((int)captured.Length)).IndexOf(expected) >= 0) return;
                            Require(captured.Length <= 16 * 1024, "Partial fixture output exceeded its bound.");
                        }
                        throw new TimeoutException("The native console did not observe " + marker);
                    }
                });
                Run("F06 terminal preparation respects root drain and failed claim publication", evidence =>
                {
                    var registry = ContractRegistry.Load(args[5]);
                    var coordinator = Directory.CreateDirectory(Path.Combine(runDirectory, "terminal-prepare-authority")).FullName;
                    using var fixture = new Fixture(node, nodeDigest, runDirectory);
                    using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
                    var blocked = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(runDirectory, "terminal-prepare-drained")).FullName).Binding;
                    var owner = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(runDirectory, "terminal-prepare-active")).FullName).Binding;
                    var launchId = Guid.NewGuid().ToString("D");
                    var slot = authority.HoldResources(owner, launchId, true, null).Single();
                    var writer = new WriterLease(Guid.NewGuid().ToString("D"), 1, Guid.NewGuid().ToString("D"));
                    authority.BeginRootDrain(blocked);
                    var record = Path.Combine(coordinator, ".chipdeck-authority.json");
                    var before = File.ReadAllBytes(record);
                    Refuse(blocked, "ResourceBusy", null);
                    fixture.RequireDrained();
                    using (File.Open(record, FileMode.Open, FileAccess.Read, FileShare.Read))
                        Refuse(owner, "OwnerRecoveryRequired", [slot.ClaimId]);
                    fixture.RequireDrained();
                    AssertNoMarker(fixture.Marker);
                    Require(File.ReadAllBytes(record).AsSpan().SequenceEqual(before), "Failed terminal preparation changed the original occupancy.");
                    evidence["retainedSlot"] = slot.ClaimId;

                    void Refuse(RootOwnerBinding binding, string code, IReadOnlyList<string>? resources)
                    {
                        try
                        {
                            authority.PrepareTerminal(binding, launchId, Guid.NewGuid().ToString("D"), 1, writer,
                                fixture.Command("tree"), fixture.Directory, fixture.Jobs, nodeDigest, 80, 24, resources);
                        }
                        catch (ContractError error) when (error.Code == code) { return; }
                        throw new InvalidOperationException("Expected terminal preparation refusal: " + code);
                    }
                });

                Run("F06 root terminal drain stops only its registered processes even if fence persistence fails", evidence =>
                {
                    var registry = ContractRegistry.Load(args[5]);
                    using var authority = HostAuthority.Open(Directory.CreateDirectory(Path.Combine(runDirectory, "drain-authority")).FullName,
                        registry, "0.1.0-alpha.1");
                    var firstPath = Directory.CreateDirectory(Path.Combine(runDirectory, "drain-first-root")).FullName;
                    var secondPath = Directory.CreateDirectory(Path.Combine(runDirectory, "drain-second-root")).FullName;
                    var firstOwner = authority.ClaimRoot(firstPath);
                    var secondOwner = authority.ClaimRoot(secondPath);
                    using var firstFixture = new Fixture(node, nodeDigest, runDirectory);
                    using var secondFixture = new Fixture(node, nodeDigest, runDirectory);
                    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The current harness executable is unknown.");
                    using var image = File.OpenRead(executable);
                    var digest = Convert.ToHexStringLower(SHA256.HashData(image));
                    var firstSession = Prepare(firstOwner, firstFixture);
                    var secondSession = Prepare(secondOwner, secondFixture);
                    var firstHealthy = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(runDirectory, "drain-healthy-root")).FullName);
                    using var firstProcess = Process.GetProcessById(firstSession.ProcessId);
                    using var secondProcess = Process.GetProcessById(secondSession.ProcessId);
                    _ = firstProcess.Handle;
                    _ = secondProcess.Handle;
                    var done = authority.DrainRoot(firstOwner.Binding);
                    Require(done.FenceError is null && done.Stopped.SequenceEqual(new[] { firstSession.Target }) && done.Unresolved.Length == 0,
                        "The first drain did not persist a fence and settle its exact terminal.");
                    Require(firstProcess.WaitForExit((int)Deadline.TotalMilliseconds) && !secondProcess.HasExited,
                        "Root drain stopped the wrong process tree or did not stop its own.");
                    Require(firstOwner.Descriptor.State == "draining", "The drained root still advertises admission.");
                    try
                    {
                        firstSession.Resume();
                        throw new InvalidOperationException("The drained root admitted a terminal resume.");
                    }
                    catch (ContractError error) when (error.Code == "ResourceBusy") { }
                    var repeated = authority.DrainRoot(firstOwner.Binding);
                    Require(repeated.FenceError is null && repeated.Stopped.Length == 0 && repeated.Unresolved.Length == 0,
                        "Repeating root drain included an already settled terminal.");
                    var ownerFile = Path.Combine(secondPath, ".chipdeck-owner.json");
                    var beforeFence = File.ReadAllBytes(ownerFile);
                    // Authority reads still work; the held handle refuses atomic replacement.
                    using (File.Open(ownerFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        var blocked = authority.DrainRoot(secondOwner.Binding);
                        Require(blocked.FenceError == "OwnerRecoveryRequired" && blocked.Stopped.SequenceEqual(new[] { secondSession.Target }) &&
                            blocked.Unresolved.Length == 0 && secondProcess.WaitForExit((int)Deadline.TotalMilliseconds),
                            "An unavailable durable fence prevented control of an existing owned terminal or was reported as persisted.");
                        evidence["blockedFence"] = blocked;
                        Require(authority.HoldResources(firstHealthy.Binding, Guid.NewGuid().ToString("D"), true, null).Length == 1,
                            "A root-only publish failure blocked a healthy root's admission.");
                        RefuseAdmission(() => authority.HoldResources(secondOwner.Binding, Guid.NewGuid().ToString("D"), true, null), "ResourceBusy");
                    }
                    Require(File.ReadAllBytes(ownerFile).AsSpan().SequenceEqual(beforeFence),
                        "A failed fence publication changed the original owner record.");
                    Require(authority.BeginRootDrain(secondOwner.Binding).State == "draining", "A later explicit drain could not persist the fence.");

                    static void RefuseAdmission(Action action, string code)
                    {
                        try { action(); }
                        catch (ContractError error) when (error.Code == code) { return; }
                        throw new InvalidOperationException("Expected root admission refusal: " + code);
                    }
                    evidence["persistedFence"] = done;
                    evidence["survivingOtherRootPid"] = secondSession.ProcessId;
                    // The owner descriptor, not process exit alone, must record the barrier.
                    using var ownerDocument = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(firstPath, ".chipdeck-owner.json")));
                    Require(ownerDocument.RootElement.GetProperty("state").GetString() == "draining",
                        "The first root's drain was not durably recorded.");

                    ConPtySession Prepare(RootOwner owner, Fixture fixture)
                    {
                        var id = Guid.NewGuid();
                        var command = new CommandSpec(executable,
                            [typeof(Program).Assembly.Location, "--pty-child", scratch, id.ToString("N")], "exe");
                        var writer = new WriterLease(Guid.NewGuid().ToString("D"), 1, Guid.NewGuid().ToString("D"));
                        var session = authority.PrepareTerminal(owner.Binding, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), 1,
                            writer, command, fixture.Directory, fixture.Jobs, digest, 80, 24);
                        // Registration is durable before the child is permitted to execute.
                        AssertNoMarker(PtyMarker(scratch, id));
                        session.Resume();
                        WaitUntil(() => File.Exists(PtyMarker(scratch, id)), "Root terminal never reached its application entry.");
                        return session;
                    }
                });
                Run("F06 root drain stops exact registered Node trees and retains a failed durable stop", evidence =>
                {
                    const string version = "0.1.0-alpha.1";
                    var registry = ContractRegistry.Load(args[5]);
                    var coordinator = Directory.CreateDirectory(Path.Combine(runDirectory, "process-drain-authority")).FullName;
                    var recordFile = Path.Combine(coordinator, ".chipdeck-authority.json");
                    using var first = new Fixture(node, nodeDigest, runDirectory);
                    using var second = new Fixture(node, nodeDigest, runDirectory);
                    using var suspended = new Fixture(node, nodeDigest, runDirectory);
                    using var authority = HostAuthority.Open(coordinator, registry, version);
                    var ownerA = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(runDirectory, "process-root-a")).FullName).Binding;
                    var ownerB = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(runDirectory, "process-root-b")).FullName).Binding;
                    var operation = Guid.NewGuid().ToString("D");
                    var aResources = authority.HoldResources(ownerA, operation, true, first.Directory,
                        [new DeviceClaimIdentity("retained-fixture", Guid.NewGuid().ToString("D"), 0, 0)]);
                    var bResources = authority.HoldResources(ownerB, operation, true, second.Directory);
                    var processResources = aResources.Where(resource => resource.ResourceKind is "agent-slot" or "project").ToArray();
                    RefuseProcess(() => Prepare(ownerA, operation, first, [bResources[0].ClaimId]), "OperationConflict");
                    RefuseProcess(() => Prepare(ownerA, operation, first, [aResources.Single(resource => resource.ResourceKind == "device").ClaimId]), "OperationConflict");
                    var claimA = Prepare(ownerA, operation, first, processResources.Select(resource => resource.ClaimId).ToArray());
                    var claimB = Prepare(ownerB, operation, second, bResources.Select(resource => resource.ClaimId).ToArray());
                    var unstarted = Prepare(ownerA, Guid.NewGuid().ToString("D"), suspended);
                    Require(State(claimA) == "registered" && State(claimB) == "registered" && State(unstarted) == "registered",
                        "The original claims were not durable before resume.");
                    AssertNoMarker(first.Marker);
                    RefuseProcess(() => Prepare(ownerA, operation, first), "OperationConflict");
                    RefuseProcess(() => authority.ResumeRootProcess(ownerB, claimA.ClaimId), "OperationConflict");
                    authority.ResumeRootProcess(ownerA, claimA.ClaimId);
                    RefuseProcess(() => authority.ResumeRootProcess(ownerA, claimA.ClaimId), "OperationConflict");
                    authority.ResumeRootProcess(ownerB, claimB.ClaimId);
                    using var firstMarker = first.WaitForMarker();
                    using var secondMarker = second.WaitForMarker();
                    using var firstProcess = Process.GetProcessById(claimA.Process.Identity.Pid);
                    using var secondProcess = Process.GetProcessById(claimB.Process.Identity.Pid);
                    using var firstDescendant = Process.GetProcessById(first.WaitForDescendant());
                    using var secondDescendant = Process.GetProcessById(second.WaitForDescendant());
                    using var neverStarted = Process.GetProcessById(unstarted.Process.Identity.Pid);
                    _ = firstProcess.Handle; _ = secondProcess.Handle; _ = firstDescendant.Handle;
                    _ = secondDescendant.Handle; _ = neverStarted.Handle;
                    RefuseProcess(() => authority.HoldResources(ownerB, Guid.NewGuid().ToString("D"), true, first.Directory), "ResourceBusy");
                    var drained = authority.DrainRoot(ownerA);
                    Require(drained.FenceError is null && drained.ProcessRecordError is null && drained.UnresolvedProcesses.Length == 0 &&
                        drained.StoppedProcesses.ToHashSet().SetEquals([claimA.ClaimId, unstarted.ClaimId]),
                        "The root did not settle only its own registered process claims.");
                    Require(firstProcess.WaitForExit(2000) && firstDescendant.WaitForExit(2000) && neverStarted.WaitForExit(2000) &&
                        !secondProcess.HasExited && !secondDescendant.HasExited, "Drain stopped the wrong Job or lost a descendant.");
                    Require(State(claimA) == "stopped" && State(unstarted) == "stopped" && State(claimB) == "registered",
                        "Stop settlement changed another root or was not durable.");
                    var released = authority.HoldResources(ownerA, operation, true, first.Directory,
                        [new DeviceClaimIdentity("retained-fixture", aResources.Single(resource => resource.ResourceKind == "dut").ResourceIdentity, 0, 0)]);
                    Require(released.All(resource => resource.State == (processResources.Any(owned => owned.ClaimId == resource.ClaimId) ? "released" : "held")),
                        "Job drain released a device or left the bound slot/project occupied.");
                    var reuse = authority.HoldResources(ownerB, Guid.NewGuid().ToString("D"), true, first.Directory);
                    Require(reuse.All(resource => resource.FencingToken > bResources[^1].FencingToken), "Reacquiring the project reused the old fencing token.");
                    evidence["processClaimsAfterStop"] = released;
                    RefuseProcess(() => Prepare(ownerA, Guid.NewGuid().ToString("D"), suspended), "ResourceBusy");
                    RefuseProcess(() => authority.ResumeRootProcess(ownerA, unstarted.ClaimId), "ResourceBusy");
                    AssertNoMarker(suspended.Marker);
                    Require(authority.DrainRoot(ownerA).StoppedProcesses.Length == 0, "Drain reported a confirmed stop twice.");
                    var before = File.ReadAllBytes(recordFile);
                    using (File.Open(recordFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        var blocked = authority.DrainRoot(ownerB);
                        Require(blocked.FenceError is null && blocked.ProcessRecordError == "OwnerRecoveryRequired" &&
                            blocked.StoppedProcesses.SequenceEqual(new[] { claimB.ClaimId }) && blocked.UnresolvedProcesses.Length == 0 &&
                            secondProcess.WaitForExit(2000) && secondDescendant.WaitForExit(2000),
                            "Metadata replacement failure hid or prevented an exact stop.");
                        evidence["blockedStopRecord"] = blocked;
                    }
                    Require(File.ReadAllBytes(recordFile).AsSpan().SequenceEqual(before) && State(claimB) == "registered",
                        "A failed publication erased the original claim.");
                    using (var durable = JsonDocument.Parse(before))
                    {
                        var resources = durable.RootElement.GetProperty("resourceClaims").EnumerateArray().ToArray();
                        Require(bResources.All(held => resources.Single(resource => resource.GetProperty("claimId").GetString() == held.ClaimId)
                            .GetProperty("state").GetString() == "held"), "Failed stop publication released another root's resources.");
                    }
                    authority.Dispose();
                    RefuseProcess(() => { using var reopened = HostAuthority.Open(coordinator, registry, version); }, "OwnerRecoveryRequired");
                    Require(File.ReadAllBytes(recordFile).AsSpan().SequenceEqual(before), "Refused recovery changed claim evidence.");
                    evidence["confirmedRootDrain"] = drained;
                    evidence["retainedProcessClaim"] = claimB;
                    evidence["descendantPids"] = new[] { firstDescendant.Id, secondDescendant.Id };

                    RootProcessClaim Prepare(RootOwnerBinding owner, string id, Fixture fixture, IReadOnlyList<string>? resources = null) =>
                        authority.PrepareRootProcess(owner, id, fixture.Command("tree"), fixture.Directory, first.Jobs, nodeDigest,
                            executionResourceClaimIds: resources);

                    string? State(RootProcessClaim claim)
                    {
                        using var published = JsonDocument.Parse(File.ReadAllBytes(recordFile));
                        var item = published.RootElement.GetProperty("processClaims").EnumerateArray()
                            .Single(value => value.GetProperty("claimId").GetString() == claim.ClaimId);
                        Require(item.GetProperty("operationId").GetString() == claim.OperationId &&
                            item.GetProperty("process").GetProperty("creationFileTime").GetString() == claim.Process.CreationFileTime,
                            "The persisted claim did not bind its original operation and process evidence.");
                        return item.GetProperty("state").GetString();
                    }

                    static void RefuseProcess(Action action, string code)
                    {
                        try { action(); }
                        catch (ContractError error) when (error.Code == code) { return; }
                        throw new InvalidOperationException("Expected native refusal " + code);
                    }
                });
                Run("F06 owned workspace startup binds the real SQLite writer over inherited handles", evidence =>
                {
                    var registry = ContractRegistry.Load(args[5]);
                    var runtime = args[7];
                    var digest = args[10];
                    using var fixture = new Fixture(node, nodeDigest, runDirectory);
                    using var authority = HostAuthority.Open(Directory.CreateDirectory(Path.Combine(runDirectory, "workspace-authority")).FullName,
                        registry, "0.1.0-alpha.1");
                    var root = Directory.CreateDirectory(Path.Combine(runDirectory, "workspace-root")).FullName;
                    var owner = authority.ClaimRoot(root).Binding;
                    var ledger = Path.Combine(root, "workspace.sqlite");
                    Refuse(() => Open(false), "HostAuthorityUnavailable");
                    Require(!File.Exists(ledger), "A failed open recreated the ledger.");
                    Refuse(() => Open(true, new string('0', 64)), "OwnerIdentityMismatch");
                    Require(!File.Exists(ledger), "A mismatched runtime manifest started a writer.");
                    var dependency = Path.Combine(runtime, "packages/workspace-service/src/store.ts");
                    var dependencyBytes = File.ReadAllBytes(dependency);
                    File.AppendAllText(dependency, "\n// modified isolated fixture\n");
                    try
                    {
                        Refuse(() => Open(true), "OwnerIdentityMismatch");
                        Require(!File.Exists(ledger), "A modified transitive dependency started a writer.");
                    }
                    finally { File.WriteAllBytes(dependency, dependencyBytes); }
                    var schemaPath = Path.Combine(args[5], "unlisted-fixture.json");
                    File.WriteAllText(schemaPath, "{\"$defs\":{\"UnlistedFixture\":{\"type\":\"string\"}}}");
                    try
                    {
                        Refuse(() => Open(true), "OwnerIdentityMismatch");
                        Require(!File.Exists(ledger), "An unlisted runtime schema started a writer.");
                    }
                    finally { File.Delete(schemaPath); }
                    var authorityRecord = Path.Combine(runDirectory, "workspace-authority", ".chipdeck-authority.json");
                    var first = Open(true, afterAcknowledged: () =>
                    {
                        var original = File.ReadAllBytes(authorityRecord);
                        Refuse(() => Open(false), "ResourceBusy");
                        Require(File.ReadAllBytes(authorityRecord).AsSpan().SequenceEqual(original),
                            "A competing startup created a durable process claim before refusal.");
                    });
                    using var child = Process.GetProcessById(first.Claim.Process.Identity.Pid);
                    using (first)
                    {
                        _ = child.Handle;
                        Require(File.Exists(ledger) && fixture.Jobs.All(job => job.Members().Contains(child.Id)),
                            "The acknowledged Node writer did not open its root ledger inside its Jobs.");
                        Refuse(() => Open(false), "ResourceBusy");
                        var dependencyWritable = false;
                        try { using var writer = File.Open(dependency, FileMode.Open, FileAccess.Write, FileShare.Read); dependencyWritable = true; }
                        catch (IOException) { }
                        Require(!dependencyWritable, "The authenticated runtime dependency was writable while the workspace was active.");
                    }
                    Require(child.WaitForExit(2000) && child.ExitCode == 0, "Workspace did not close when the private channel closed.");
                    authority.StopRootProcess(owner, first.Claim.ClaimId);
                    var before = File.ReadAllBytes(ledger);
                    using var reopened = Open(false);
                    Require(reopened.Claim.Owner == owner && reopened.Claim.ClaimId != first.Claim.ClaimId,
                        "Workspace reopen lost its root binding or reused the process claim.");
                    var drained = authority.DrainRoot(owner);
                    Require(drained.ProcessRecordError is null && drained.StoppedProcesses.SequenceEqual([reopened.Claim.ClaimId]) &&
                        File.ReadAllBytes(ledger).SequenceEqual(before), "Root drain or recovery replaced an unchanged ledger.");
                    evidence["workspacePid"] = first.Claim.Process.Identity.Pid;
                    evidence["workspaceImageDigest"] = first.Claim.Process.Identity.ExecutableDigest;
                    evidence["runtimeManifestDigest"] = digest;
                    evidence["reopenClaimId"] = reopened.Claim.ClaimId;
                    var racingRoot = Directory.CreateDirectory(Path.Combine(runDirectory, "workspace-drain-race")).FullName;
                    var racingOwner = authority.ClaimRoot(racingRoot).Binding;
                    Refuse(() => WorkspaceBootstrap.BindAsync(authority, racingOwner, Guid.NewGuid().ToString("D"), node, nodeDigest,
                        runtime, digest, fixture.Jobs, true, () => authority.BeginRootDrain(racingOwner)).GetAwaiter().GetResult(), "ResourceBusy");
                    fixture.RequireDrained();
                    var stoppedRoot = Directory.CreateDirectory(Path.Combine(runDirectory, "workspace-stopped-race")).FullName;
                    var stoppedOwner = authority.ClaimRoot(stoppedRoot).Binding;
                    Refuse(() => WorkspaceBootstrap.BindAsync(authority, stoppedOwner, Guid.NewGuid().ToString("D"), node, nodeDigest,
                        runtime, digest, fixture.Jobs, true, () =>
                        {
                            var result = authority.DrainRoot(stoppedOwner);
                            Require(result.FenceError is null && result.ProcessRecordError is null && result.StoppedProcesses.Length == 1,
                                "Concurrent drain did not persist the original workspace stop.");
                        }).GetAwaiter().GetResult(), "ResourceBusy");
                    fixture.RequireDrained();

                    WorkspaceBootstrap Open(bool create, string? manifestDigest = null, Action? afterAcknowledged = null) =>
                        WorkspaceBootstrap.BindAsync(authority, owner, Guid.NewGuid().ToString("D"), node, nodeDigest,
                            runtime, manifestDigest ?? digest, fixture.Jobs, create, afterAcknowledged).GetAwaiter().GetResult();

                    static void Refuse(Func<WorkspaceBootstrap> launch, string code)
                    {
                        try { using var ignored = launch(); }
                        catch (ContractError error) when (error.Code == code) { return; }
                        throw new InvalidOperationException("Expected workspace bootstrap refusal " + code);
                    }
                });
                Run("F06 failed process claim publication leaves no suspended child", evidence =>
                {
                    var registry = ContractRegistry.Load(args[5]);
                    var coordinator = Directory.CreateDirectory(Path.Combine(runDirectory, "claim-failure-authority")).FullName;
                    using var fixture = new Fixture(node, nodeDigest, runDirectory);
                    using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
                    var owner = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(runDirectory, "claim-failure-root")).FullName).Binding;
                    var record = Path.Combine(coordinator, ".chipdeck-authority.json");
                    var before = File.ReadAllBytes(record);
                    using (File.Open(record, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        try
                        {
                            authority.PrepareRootProcess(owner, Guid.NewGuid().ToString("D"), fixture.Command("tree"), fixture.Directory,
                                fixture.Jobs, nodeDigest);
                            throw new InvalidOperationException("Process claim unexpectedly published while replacement was denied.");
                        }
                        catch (ContractError error) when (error.Code == "OwnerRecoveryRequired") { }
                    }
                    fixture.RequireDrained();
                    AssertNoMarker(fixture.Marker);
                    Require(before.AsSpan().SequenceEqual(File.ReadAllBytes(record)), "A failed prepare rewrote the authority record.");
                    evidence["remainingMembers"] = fixture.Jobs.Select(job => job.Members()).ToArray();
                });
                Run("F06 workspace Journal reconciles real terminal disconnect without writing the same input twice", evidence =>
                {
                    var registry = ContractRegistry.Load(args[5]);
                    var runtime = args[7];
                    var manifestDigest = args[10];
                    var root = Directory.CreateDirectory(Path.Combine(runDirectory, "workspace-terminal-root")).FullName;
                    using var fixture = new Fixture(node, nodeDigest, runDirectory);
                    using var authority = HostAuthority.Open(Directory.CreateDirectory(Path.Combine(runDirectory, "workspace-terminal-authority")).FullName,
                        registry, "0.1.0-alpha.1");
                    var owner = authority.ClaimRoot(root).Binding;
                    var writer = new WriterLease(Id(), 1, Id());
                    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The current harness executable is unknown.");
                    var imageDigest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(executable)));
                    var custodyRecord = Path.Combine(Path.GetDirectoryName(root)!, "workspace-terminal-authority", ".chipdeck-authority.json");
                    var terminalOperation = Id();
                    var terminalSlot = authority.HoldResources(owner, terminalOperation, true, null).Single();
                    var command = new CommandSpec(executable,
                        [typeof(Program).Assembly.Location, "--pty-child-count", scratch, Guid.NewGuid().ToString("N")], "exe");
                    var terminalId = Id();
                    var staleSession = authority.PrepareTerminal(owner, Id(), terminalId, 1, writer, command, fixture.Directory,
                        fixture.Jobs, imageDigest, 80, 24);
                    staleSession.Close(staleSession.Target);
                    var session = authority.PrepareTerminal(owner, terminalOperation, terminalId, 2, writer, command, fixture.Directory,
                        fixture.Jobs, imageDigest, 80, 24, [terminalSlot.ClaimId]);
                    var target = session.Target;
                    var contextFile = Path.Combine(fixture.Directory, "terminal-test-context.json");
                    File.WriteAllBytes(contextFile, AuthorityJson.Bytes(new { owner, target }));
                    using (var seeded = FixtureLedger("seed")) { }
                    using var terminalProcess = Process.GetProcessById(session.ProcessId);
                    _ = terminalProcess.Handle;
                    session.Resume();
                    var transcript = new StringBuilder();
                    var read = new byte[1024];
                    ReadUntil("PTY-READY-芯舟");
                    var workspace = OpenWorkspace();
                    using var workspaceProcess = Process.GetProcessById(workspace.Claim.Process.Identity.Pid);
                    var operationId = Id();
                    var nextId = Id();
                    var replyDrops = 0;
                    var discoveryPeer = NativeIdentity.Current();
                    using var discovery = new AuthorityPipeServer(authority, [discoveryPeer]);
                    var payload = Input(1, "x");
                    JsonElement original;
                    using (workspace)
                    {
                        _ = workspaceProcess.Handle;
                        var beforeAttach = File.ReadAllBytes(custodyRecord);
                        try
                        {
                            Attach(workspace, staleSession);
                            throw new InvalidOperationException("Workspace attached a closed terminal generation.");
                        }
                        catch (ContractError error) when (error.Code == "TerminalTargetStale") { }
                        Require(!workspaceProcess.HasExited && File.ReadAllBytes(custodyRecord).AsSpan().SequenceEqual(beforeAttach),
                            "Refusing an old terminal changed the workspace process or durable authority.");
                        Attach(workspace);
                        var description = AuthorityPipeClient.DescribeAsync(authority.Descriptor, discoveryPeer, Deadline).GetAwaiter().GetResult();
                        Require(description.Descriptor == authority.Descriptor && !description.ExecutionAvailable,
                            "Attaching a terminal displaced authenticated discovery or made it executable.");
                        original = Control(new { name = "terminal.write", operationId, payload });
                        Require(original.GetProperty("state").GetString() == "interrupted" &&
                            original.GetProperty("result").GetProperty("writeResult").GetString() == "unknown", "Lost acknowledgement was reported as settled.");
                    }
                    Require(workspaceProcess.WaitForExit(2000) && workspaceProcess.ExitCode == 0, "Original workspace did not close its ledger.");
                    authority.StopRootProcess(owner, workspace.Claim.ClaimId);
                    var originalWorkspace = workspace.Claim;
                    workspace = OpenWorkspace();
                    using var recoveredProcess = Process.GetProcessById(workspace.Claim.Process.Identity.Pid);
                    using (workspace)
                    {
                        _ = recoveredProcess.Handle;
                        Require(workspace.Claim.ClaimId != originalWorkspace.ClaimId && workspace.Claim.Process != originalWorkspace.Process,
                            "Recovery reused the original workspace process.");
                        Attach(workspace);
                        Require(Control(new { name = "terminal.status", operationId }).GetRawText() == original.GetRawText(),
                            "The restarted workspace did not read the original interrupted receipt from SQLite.");
                        var proof = Control(new { name = "terminal.reconcileWrite", operationId });
                        Require(proof.GetProperty("writeResult").GetString() == "written" && proof.GetProperty("writtenBytes").GetInt32() == 1,
                            "Real Node could not read original native write evidence.");
                        var repeat = Control(new { name = "terminal.write", operationId, payload });
                        Require(repeat.GetRawText() == original.GetRawText() && replyDrops == 1, "Original operation re-dispatched or changed receipt.");
                        Require(Control(new { name = "terminal.write", operationId = nextId, payload = Input(2, "y") })
                            .GetProperty("state").GetString() == "interrupted" && replyDrops == 2, "Next sequence did not reach the real console.");
                        evidence["originalOperationId"] = operationId;
                        evidence["originalReceipt"] = original;
                        evidence["observedWrite"] = proof;
                    }
                    Require(recoveredProcess.WaitForExit(2000) && recoveredProcess.ExitCode == 0, "Recovered workspace failed to close its ledger.");
                    using var inspected = FixtureLedger("inspect");
                    var journal = inspected.RootElement.GetProperty("operations").EnumerateArray().ToArray();
                    Require(journal.Length == 2 && journal[0].GetProperty("history").EnumerateArray().Any(step =>
                        step.GetProperty("kind").GetString() == "verified" && step.GetProperty("terminalResult").GetProperty("writtenBytes").GetInt32() == 1) &&
                        inspected.RootElement.GetProperty("holds").EnumerateArray().Single().GetProperty("operationId").GetString() == nextId,
                        "The real reopened ledger did not preserve proof or released another unknown operation.");
                    evidence["workspacePid"] = workspaceProcess.Id;
                    evidence["recoveredWorkspacePid"] = recoveredProcess.Id;
                    evidence["consoleTranscript"] = transcript.ToString();
                    evidence["nativeWrites"] = replyDrops;
                    Require(!terminalProcess.HasExited, "Console exited before the failed-close scenario.");
                    var originalClaims = File.ReadAllBytes(custodyRecord);
                    using (File.Open(custodyRecord, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        try
                        {
                            session.Close(target);
                            throw new InvalidOperationException("Terminal close reported durable success without publishing its settlement.");
                        }
                        catch (ContractError error) when (error.Code == "OwnerRecoveryRequired") { }
                    }
                    Require(terminalProcess.WaitForExit((int)Deadline.TotalMilliseconds) &&
                        File.ReadAllBytes(custodyRecord).AsSpan().SequenceEqual(originalClaims),
                        "Failed terminal settlement did not stop the original process or changed its held occupancy.");
                    evidence["failedCloseRetainedClaim"] = target.ProcessClaimId;

                    static string Id() => Guid.NewGuid().ToString("D");
                    TerminalWriteRequest Input(long sequence, string text) => new(target, writer.Id, writer.Epoch, sequence,
                        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))), Convert.ToBase64String(Encoding.UTF8.GetBytes(text)));
                    JsonElement Control<T>(T request) => workspace.ExchangeControlAsync(request).GetAwaiter().GetResult();
                    WorkspaceBootstrap OpenWorkspace() => WorkspaceBootstrap.BindAsync(authority, owner, Id(), node, nodeDigest,
                        runtime, manifestDigest, fixture.Jobs, false).GetAwaiter().GetResult();
                    void Attach(WorkspaceBootstrap process, ConPtySession? selected = null) => process.AttachTerminalAsync(authority, selected ?? session, "native-test", "fixture-operator", 1, 1,
                        new string('a', 64), new string('b', 64), (reservation, _) =>
                        {
                            replyDrops++;
                            ReadUntil(reservation.OperationId == operationId ? "PTY-INPUT-ONCE-80x24" : "PTY-NEXT-y");
                            return Task.CompletedTask;
                        }).GetAwaiter().GetResult();
                    void ReadUntil(string marker)
                    {
                        var watch = Stopwatch.StartNew();
                        while (watch.Elapsed < TimeSpan.FromSeconds(1.5))
                        {
                            var length = session.ReadOutput(read, TimeSpan.FromMilliseconds(25), default);
                            if (length != 0) transcript.Append(Encoding.UTF8.GetString(read, 0, length));
                            if (transcript.ToString().Contains(marker, StringComparison.Ordinal)) return;
                        }
                        throw new InvalidOperationException("Expected terminal observation: " + marker + "; observed: " + transcript);
                    }
                    JsonDocument FixtureLedger(string mode)
                    {
                        var start = new ProcessStartInfo(node) { UseShellExecute = false, CreateNoWindow = true,
                            RedirectStandardOutput = true, RedirectStandardError = true };
                        start.Environment.Remove("NODE_OPTIONS");
                        foreach (var argument in new[] { args[9], mode, root, contextFile }) start.ArgumentList.Add(argument);
                        using var helper = Process.Start(start) ?? throw new IOException("Could not run isolated ledger helper.");
                        var output = helper.StandardOutput.ReadToEndAsync();
                        var error = helper.StandardError.ReadToEndAsync();
                        if (!helper.WaitForExit(5000))
                        {
                            helper.Kill();
                            throw new TimeoutException("Isolated ledger helper did not exit.");
                        }
                        Require(helper.ExitCode == 0, error.GetAwaiter().GetResult());
                        return JsonDocument.Parse(mode == "inspect" ? output.GetAwaiter().GetResult() : "null");
                    }
                });
                Run("F06 Host observes an exact legacy drain without contacting a wrong peer", evidence =>
                    LegacyDrainChecks.Run(runDirectory, args[12], evidence));
                Run("F06 legacy fence retains authenticated replies without conflating drain", evidence =>
                    LegacyDrainChecks.RunFence(runDirectory, args[12], evidence));
                Run("F06 legacy common admission owns actual process lifecycle and shared resources", evidence =>
                    LegacyAdmissionChecks.Run(runDirectory, args[5], args[12], node, "lifecycle", evidence));
                Run("F06 legacy lost resume reply queries the original attempt without replay", evidence =>
                    LegacyAdmissionChecks.Run(runDirectory, args[5], args[12], node, "reply-loss", evidence));
                Run("F06 legacy ledger publication failure retains original Host resource claims", evidence =>
                    LegacyAdmissionChecks.Run(runDirectory, args[5], args[12], node, "ledger-failure", evidence));
                Run("F06 legacy root drain fences resume while retaining stop control", evidence =>
                    LegacyAdmissionChecks.Run(runDirectory, args[5], args[12], node, "drain", evidence));
                Run("F06 legacy stop publication failure drains only its tree and retains claims", evidence =>
                    LegacyAdmissionChecks.Run(runDirectory, args[5], args[12], node, "stop-failure", evidence));
                Run("F06 legacy ledger failure cannot prevent original Host stop", evidence =>
                    LegacyAdmissionChecks.Run(runDirectory, args[5], args[12], node, "legacy-stop-failure", evidence));
                Run("F06 populated legacy root preserves history and transfers original Job custody", evidence =>
                    LegacyEnrollmentChecks.Run(runDirectory, args[5], args[12], node, "lifecycle", evidence));
                Run("F06 populated legacy status preserves paged history after Host reservation", evidence =>
                    LegacyEnrollmentChecks.Run(runDirectory, args[5], args[12], node, "large-status", evidence));
                Run("F06 populated legacy enrollment refuses outstanding original attempts", evidence =>
                    LegacyEnrollmentChecks.Run(runDirectory, args[5], args[12], node, "pending", evidence));
                Run("F06 populated legacy enrollment refuses a stale Monitor epoch unchanged", evidence =>
                    LegacyEnrollmentChecks.Run(runDirectory, args[5], args[12], node, "stale", evidence));
                Run("F06 populated legacy enrollment rejects archived attempt reuse without changing history", evidence =>
                    LegacyEnrollmentChecks.Run(runDirectory, args[5], args[12], node, "archived-collision", evidence));
                Run("F06 populated legacy retirement publication failure preserves history and blocks fallback", evidence =>
                    LegacyEnrollmentChecks.Run(runDirectory, args[5], args[12], node, "publication-failure", evidence));
                Run("F06 interrupted legacy enrollment retains history and refuses ordinary fallback", evidence =>
                    LegacyEnrollmentChecks.Run(runDirectory, args[5], args[12], node, "interrupted", evidence));
                Run("F06 populated legacy batch enrollment preserves history and transfers original Job custody", evidence =>
                    LegacyDrainedBatchChecks.Run(runDirectory, args[5], args[12], node, "lifecycle", evidence));
                Run("F06 populated legacy batch enrollment refuses an outstanding member attempt unchanged", evidence =>
                    LegacyDrainedBatchChecks.Run(runDirectory, args[5], args[12], node, "pending-member", evidence));
                Run("F06 populated legacy batch enrollment rejects archived member reuse without changing history", evidence =>
                    LegacyDrainedBatchChecks.Run(runDirectory, args[5], args[12], node, "archived-member", evidence));
                Run("F06 populated legacy batch enrollment refuses a settled member attempt unchanged", evidence =>
                    LegacyDrainedBatchChecks.Run(runDirectory, args[5], args[12], node, "settled-member", evidence));
                Run("F06 populated legacy batch enrollment refuses a member matching a retained queue claim unchanged", evidence =>
                    LegacyDrainedBatchChecks.Run(runDirectory, args[5], args[12], node, "claim-member", evidence));
                Run("F06 interrupted legacy batch enrollment retains history and refuses ordinary fallback", evidence =>
                    LegacyDrainedBatchChecks.Run(runDirectory, args[5], args[12], node, "interrupted", evidence));
                Run("F06 enrolled legacy root refuses ordinary entries and privileged operations unchanged", evidence =>
                    LegacyEntryRefusalChecks.Run(runDirectory, args[5], args[12], node, "enrolled-root", evidence));
                Run("F06 enrolled legacy rollback refuses admission before acquiring Host claims", evidence =>
                    LegacyEntryRefusalChecks.Run(runDirectory, args[5], args[12], node, "rollback-before-reserve", evidence));
                Run("F06 supported legacy worker refuses execution after monitor exit and ledger rollback", evidence =>
                    LegacyEntryRefusalChecks.Run(runDirectory, args[5], args[12], node, "rollback-after-monitor-exit", evidence));
                Run("F06 host exit rollback executes on a restored schema 6 root and stays open", evidence =>
                    LegacyEntryRefusalChecks.Run(runDirectory, args[5], args[12], node, "host-exit-rollback", evidence));
                Run("F06 planned rollback keeps a held resource reservation and records recovery-required", evidence =>
                    LegacyRollbackPlanChecks.KeepReservation(runDirectory, args[5], evidence));
                Run("F06 planned rollback records recovery-required without restoring the ledger", evidence =>
                    LegacyRollbackPlanChecks.RecordBlockedRelease(runDirectory, args[5], evidence));
                Run("F06 planned rollback does not commit while a legacy attempt is unsettled", evidence =>
                    LegacyRollbackPlanChecks.RefuseUnsettledAttempt(runDirectory, args[5], node!, evidence));
                Run("F06 planned rollback rereads the same recovery intent and refuses a different operation", evidence =>
                    LegacyRollbackPlanChecks.RereadAfterExit(runDirectory, args[5], evidence));
                Run("F06 planned rollback checks the root reservation fencing token and refuses a changed token", evidence =>
                    LegacyRollbackPlanChecks.RefuseChangedRootFence(runDirectory, args[5], evidence));
                Run("F06 planned rollback repeat recover does not revive the execution claim", evidence =>
                    LegacyRollbackPlanChecks.RefuseRepeatRecover(runDirectory, args[5], node!, evidence));
                Run("F06 legacy batch members hold distinct machine slots under one root", evidence =>
                    LegacyBatchAdmissionChecks.RunAuthority(runDirectory, args[5], node, false, evidence));
                Run("F06 cross-batch catalog validates frozen content and protocol versions", LegacySharedJoinChecks.RunContracts);
                Run("F06 explicit shared joins reject invalid provenance capacity and drain unchanged", evidence =>
                    LegacySharedJoinChecks.RunAuthority(runDirectory, args[5], node, evidence));
                Run("F06 three legacy batches share the original project and reconcile a lost join reply", evidence =>
                    LegacySharedJoinChecks.RunMonitor(runDirectory, args[5], args[12], node, "fresh", evidence));
                Run("F06 enrolled legacy cross-batch joins preserve history and original custody", evidence =>
                    LegacySharedJoinChecks.RunMonitor(runDirectory, args[5], args[12], node, "enrolled", evidence));
                Run("F06 cross-batch projection failure retains every joined claim before execution", evidence =>
                    LegacySharedJoinChecks.RunMonitor(runDirectory, args[5], args[12], node, "ledger-failure", evidence));
                Run("F06 legacy shared batch holds one physical project claim", evidence =>
                    LegacyBatchAdmissionChecks.RunAuthority(runDirectory, args[5], node, true, evidence));
                Run("F06 legacy batch capacity rejection preserves every original machine byte", evidence =>
                    LegacyBatchAdmissionChecks.RunCapacity(runDirectory, args[5], node, evidence));
                Run("F06 legacy independent batch owns separate suspended Jobs and per-member resumes", evidence =>
                    LegacyBatchAdmissionChecks.RunMonitor(runDirectory, args[5], args[12], node, "independent", evidence));
                Run("F06 legacy shared batch releases its physical project only after the last member", evidence =>
                    LegacyBatchAdmissionChecks.RunMonitor(runDirectory, args[5], args[12], node, "shared", evidence));
                Run("F06 legacy batch lost member resume reply reconciles without duplicate execution", evidence =>
                    LegacyBatchAdmissionChecks.RunMonitor(runDirectory, args[5], args[12], node, "reply-loss", evidence));
                Run("F06 legacy batch old ledger failure retains the complete Host reservation", evidence =>
                    LegacyBatchAdmissionChecks.RunMonitor(runDirectory, args[5], args[12], node, "ledger-failure", evidence));
                Run("F06 legacy shared batch last stop failure drains without releasing unknown claims", evidence =>
                    LegacyBatchAdmissionChecks.RunMonitor(runDirectory, args[5], args[12], node, "stop-failure", evidence));
                Run("F06 legacy root drain fences every batch resume and preserves targeted stop", evidence =>
                    LegacyBatchAdmissionChecks.RunMonitor(runDirectory, args[5], args[12], node, "drain", evidence));
                Run("F06 legacy shared project remains held for an uncreated batch sibling", evidence =>
                    LegacyBatchAdmissionChecks.RunMonitor(runDirectory, args[5], args[12], node, "held-sibling", evidence));
                var checks = OwnershipChecks.Run(scratch, args[5]);
                Require(checks.Count > 0, "No ownership checks were discovered.");
                cases.AddRange(checks.Select(check => new CaseResult(check.Name, check.Passed, 0, check.Error, check.Evidence)));
                var additionalChecks = new List<OwnershipCheckResult>();
                additionalChecks.AddRange(RootDrainControlChecks.Run(scratch, args[5], node, nodeDigest, args[7], args[10]));
                additionalChecks.AddRange(UserWorkspaceBootstrapChecks.Run(scratch, args[5], node, args[7], args[10]));
                additionalChecks.AddRange(ProvisioningApplyChecks.Run(scratch, args[5]));
                additionalChecks.AddRange(HostCommandBoundaryChecks.Run());
                additionalChecks.AddRange(AuthorityPathObservationChecks.Run(scratch));
                additionalChecks.AddRange(CoordinatorServiceInspectionChecks.Run(scratch));
                additionalChecks.AddRange(CoordinatorPayloadInspectionChecks.Run(scratch));
                additionalChecks.AddRange(AuthorityPlanningChecks.Run());
                additionalChecks.AddRange(AuthorityDiscoveryChecks.Run(args[5]));
                additionalChecks.AddRange(AuthorityRootClaimChecks.Run(scratch, args[5]));
                additionalChecks.AddRange(AuthorityProvisioningChecks.Run(scratch, args[5]));
                additionalChecks.AddRange(BootstrapProvisioningChecks.Run(scratch));
                additionalChecks.AddRange(ProvisioningStoreCreatorChecks.Run(scratch));
                additionalChecks.AddRange(CoordinatorServiceProcessProofChecks.Run(scratch));
                additionalChecks.AddRange(CoordinatorServiceInstallationChecks.Run(scratch));
                additionalChecks.AddRange(CoordinatorServiceScmWriterChecks.Run(scratch));
                additionalChecks.AddRange(ProvisioningPayloadStagerChecks.Run(scratch));
                additionalChecks.AddRange(CoordinatorServiceRuntimeChecks.Run(args[5]));
                additionalChecks.AddRange(CoordinatorServiceDispatcherChecks.Run(scratch));
                additionalChecks.AddRange(AuthorityStatusChecks.Run(scratch, args[5]));
                additionalChecks.AddRange(FixedProvisioningCreationChecks.Run(scratch, args[5]));
                foreach (var additional in additionalChecks)
                    cases.Add(new CaseResult(additional.Name, additional.Passed, 0, additional.Error, additional.Evidence));
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            setupError = error.GetType().Name + ": " + error.Message;
        }

        if (crashChildMode)
        {
            Console.Error.WriteLine(setupError);
            return 1;
        }

        var passed = cases.Count(item => item.Passed);
        var failed = cases.Count - passed;
        var exitCode = setupError is null && (ownershipMode ? cases.Count > 11 : cases.Count == 11) && failed == 0 ? 0 : 1;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            evidenceScope = ownershipMode ? "F06-isolated-process-and-ownership-foundation" : "F06-step2-isolated-managed-process-primitive",
            nodeExecutable = node,
            nodeExecutableSha256 = nodeDigest,
            scratch = runDirectory,
            total = cases.Count,
            passed,
            failed,
            skipped = 0,
            setupError,
            exitCode,
            checks = cases,
        }, Json));
        Console.Out.Flush();
        if (ownershipMode) StopLeakedFixtureWorkers(args[12]);
        // Fixture job-custody outlives the Monitor and keeps this process from releasing the suite in time.
        Environment.Exit(exitCode);
        return exitCode;

        void Run(string name, Action<Dictionary<string, object?>> check)
        {
            Console.Error.WriteLine("START " + name);
            var evidence = new Dictionary<string, object?>();
            var watch = Stopwatch.StartNew();
            try
            {
                check(evidence);
                cases.Add(new(name, true, watch.ElapsedMilliseconds, null, evidence));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                cases.Add(new(name, false, watch.ElapsedMilliseconds, error.GetType().Name + ": " + error.Message, evidence));
            }
            Console.Error.WriteLine($"END {name} ({watch.ElapsedMilliseconds} ms; passed={cases[^1].Passed})");
        }
    }

    private static int RunRootDrainChecks(string scratch, string schemas, string node, string runtimePath, string manifestDigest,
        string? onlyCheck = null)
    {
        using var executable = File.OpenRead(node);
        var digest = Convert.ToHexStringLower(SHA256.HashData(executable));
        Require(digest == ExpectedNodeSha256, "The supplied Node executable does not match the repository pin.");
        var checks = RootDrainControlChecks.Run(ValidateScratch(scratch), schemas, node, digest, runtimePath, manifestDigest, onlyCheck);
        if (onlyCheck is not null)
            Require(checks.Count == 1 && string.Equals(checks[0].Name, onlyCheck, StringComparison.Ordinal),
                "The requested root-drain check was not found: " + onlyCheck);
        var failures = checks.Count(check => !check.Passed);
        Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, total = checks.Count,
            passed = checks.Count - failures, failed = failures, skipped = 0, checks }, Json));
        return failures == 0 && checks.Count > 0 ? 0 : 1;
    }

    private static string PtyMarker(string scratch, Guid fixtureId) => Path.Combine(scratch, $"pty-{fixtureId:N}.started");

    private static int RunPtyChild(string scratch, Guid fixtureId, bool verifyNext = false)
    {
        using (var marker = new FileStream(PtyMarker(scratch, fixtureId), FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            marker.WriteByte(1);
        using var input = Native.CreateFile("CONIN$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        using var output = Native.CreateFile("CONOUT$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (input.IsInvalid || output.IsInvalid || !SetConsoleMode(input, 0) || !SetConsoleMode(output, 0x7)) return 73;
        if (!Write("\x1b[31mPTY-READY-芯舟\x1b[0m\r\n")) return 74;
        if (!ReadConsole(input, out var value, 1, out var count, IntPtr.Zero) || count != 1 || value != 'x') return 75;
        if (!GetConsoleScreenBufferInfo(output, out var info)) return 76;
        var columns = info.Right - info.Left + 1;
        var rows = info.Bottom - info.Top + 1;
        if (!Write($"PTY-INPUT-ONCE-{columns}x{rows}\r\n")) return 77;
        if (verifyNext)
        {
            if (!ReadConsole(input, out value, 1, out count, IntPtr.Zero) || count != 1 || value != 'y') return 78;
            if (!Write($"PTY-NEXT-{(char)value}\r\n")) return 79;
        }
        Thread.Sleep(Timeout.Infinite);
        return 0;

        bool Write(string value) => WriteConsole(output, value, (uint)value.Length, out var written, IntPtr.Zero) && written == value.Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ConsoleBufferInfo
    {
        public Native.Coord Size, Cursor;
        public ushort Attributes;
        public short Left, Top, Right, Bottom;
        public Native.Coord Maximum;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleMode(SafeFileHandle console, uint mode);

    [DllImport("kernel32.dll", EntryPoint = "ReadConsoleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadConsole(SafeFileHandle console, out ushort codeUnit, uint capacity, out uint read, IntPtr control);

    [DllImport("kernel32.dll", EntryPoint = "WriteConsoleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteConsole(SafeFileHandle console, string buffer, uint length, out uint written, IntPtr reserved);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleScreenBufferInfo(SafeFileHandle console, out ConsoleBufferInfo info);

    private static int RunCrashChild(string node, string digest, string scratch, string runDirectory, string controlPath, string? schemas,
        bool terminalMode)
    {
        Require(Path.IsPathFullyQualified(controlPath) && Directory.Exists(controlPath), "Crash control directory must already exist.");
        var controlDirectory = PhysicalDirectory.Resolve(controlPath).Path.TrimEnd(Path.DirectorySeparatorChar);
        Require(controlDirectory.StartsWith(scratch + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "Crash control directory must remain inside the isolated scratch directory.");
        var readyFile = Path.Combine(controlDirectory, "crash-ready.json");
        var releaseFile = Path.Combine(controlDirectory, "crash-release");
        Require(!File.Exists(readyFile) && !File.Exists(releaseFile), "Crash control files must be unused.");
        using var fixture = new Fixture(node, digest, runDirectory);
        var registry = schemas is null ? null : ContractRegistry.Load(schemas);
        using var authority = registry is null ? null : HostAuthority.Open(Directory.CreateDirectory(Path.Combine(controlDirectory, "coordinator")).FullName,
            registry, "0.1.0-alpha.1");
        // Do not use the child fixture's kill-on-close Jobs for this case.
        using var terminalAncestor = terminalMode ? new Job(@"Local\ChipDeck-tests-F06-pty-crash-" + Guid.NewGuid().ToString("N")) : null;
        int nodePid;
        long nodeCreationTime;
        TerminalTarget? terminalTarget = null;
        if (authority is null)
        {
            var child = fixture.Prepare(mode: "tree");
            child.Resume();
            nodePid = child.ProcessId;
            nodeCreationTime = child.CreationTime;
        }
        else if (terminalMode)
        {
            var binding = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(controlDirectory, "owned-root")).FullName).Binding;
            var operationId = Guid.NewGuid().ToString("D");
            var slot = authority.HoldResources(binding, operationId, true, null).Single();
            var session = authority.PrepareTerminal(binding, operationId, Guid.NewGuid().ToString("D"), 1,
                new WriterLease(Guid.NewGuid().ToString("D"), 1, Guid.NewGuid().ToString("D")), fixture.Command("detached-tree"),
                fixture.Directory, [terminalAncestor!], digest, 80, 24, [slot.ClaimId]);
            terminalTarget = session.Target;
            session.Resume();
            nodePid = session.ProcessId;
            nodeCreationTime = session.CreationTime;
        }
        else
        {
            var binding = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(controlDirectory, "owned-root")).FullName).Binding;
            var operationId = Guid.NewGuid().ToString("D");
            var slot = authority.HoldResources(binding, operationId, true, null).Single();
            // The parent keeps its outer Jobs open. Only the Host-owned leaf's handle closes on crash.
            var claim = authority.PrepareRootProcess(binding, operationId, fixture.Command("tree"), fixture.Directory, [], digest,
                executionResourceClaimIds: [slot.ClaimId]);
            authority.ResumeRootProcess(binding, claim.ClaimId);
            nodePid = claim.Process.Identity.Pid;
            nodeCreationTime = long.Parse(claim.Process.CreationFileTime, System.Globalization.CultureInfo.InvariantCulture);
        }
        using var marker = fixture.WaitForMarker();
        var descendantPid = fixture.WaitForDescendant();
        using var descendant = Process.GetProcessById(descendantPid);
        if (authority is null)
            Require(fixture.Jobs.All(job => job.Members().Contains(nodePid) && job.Members().Contains(descendantPid)),
                "Crash fixture tree escaped an inner Job.");
        File.WriteAllText(readyFile + ".tmp", JsonSerializer.Serialize(new
        {
            harnessPid = Environment.ProcessId,
            nodePid,
            nodeCreationTime,
            descendantPid,
            descendantCreationTime = descendant.StartTime.ToUniversalTime().ToFileTimeUtc(),
            terminalTarget,
            innerJobMembers = fixture.Jobs.Select(job => job.Members()).ToArray(),
        }, Json), new UTF8Encoding(false));
        File.Move(readyFile + ".tmp", readyFile);
        WaitUntil(() => File.Exists(releaseFile), "Parent did not acknowledge the ready crash tree.");
        // Environment.Exit deliberately bypasses every using/finally in this child harness.
        Environment.Exit(77);
        return 77;
    }

    private static string ValidateScratch(string path)
    {
        Require(Path.IsPathFullyQualified(path) && System.IO.Directory.Exists(path), "Scratch must be an existing absolute directory.");
        var resolved = PhysicalDirectory.Resolve(path).Path.TrimEnd(Path.DirectorySeparatorChar);
        var temporary = PhysicalDirectory.Resolve(Path.GetTempPath()).Path.TrimEnd(Path.DirectorySeparatorChar);
        Require(resolved.StartsWith(temporary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(resolved).StartsWith("AgentLauncher-tests-", StringComparison.Ordinal), "Scratch must be an isolated AgentLauncher-tests-* child of TEMP.");
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
        {
            Require((current.Attributes & FileAttributes.ReparsePoint) == 0, "Scratch ancestors cannot be reparse points.");
            if (string.Equals(current.FullName.TrimEnd(Path.DirectorySeparatorChar), temporary, StringComparison.OrdinalIgnoreCase)) break;
        }
        return resolved;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void ExpectFailure(Action action, string message)
    {
        try { action(); }
        catch (Exception error) when (error is not OutOfMemoryException) { return; }
        throw new InvalidOperationException(message);
    }

    private static void WaitUntil(Func<bool> completed, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!completed())
        {
            if (watch.Elapsed >= Deadline) throw new TimeoutException(message);
            Thread.Sleep(20);
        }
    }

    private static void AssertNoMarker(string marker)
    {
        var watch = Stopwatch.StartNew();
        do
        {
            Require(!File.Exists(marker), "A suspended or rejected child produced a marker.");
            Thread.Sleep(15);
        } while (watch.Elapsed < TimeSpan.FromMilliseconds(150));
    }

    private sealed record CaseResult(string Name, bool Passed, long DurationMilliseconds, string? Error, Dictionary<string, object?> Evidence);

    private sealed class Fixture : IDisposable
    {
        private readonly string node;
        private readonly string digest;
        private readonly string script;
        private readonly List<HostedProcess> children = [];
        private readonly List<string> jobNames = [];
        private bool disposed;
        public string Directory { get; }
        public string Marker { get; }
        public string CountFile => Marker + ".count";
        private string ChildMarker => Marker + ".child";
        public IReadOnlyList<Job> Jobs { get; }

        public Fixture(string node, string digest, string root)
        {
            this.node = node;
            this.digest = digest;
            Directory = Path.Combine(root, "fixture 芯舟 " + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Directory);
            Marker = Path.Combine(Directory, "marker.json");
            script = Path.Combine(Directory, "fixture.cjs");
            File.WriteAllText(script, """
                const fs = require('node:fs');
                const { spawn } = require('node:child_process');
                const [marker, mode, ...argv] = process.argv.slice(2);
                fs.appendFileSync(marker + '.count', '1\n');
                let child;
                if (mode === 'tree' || mode === 'detached-tree') {
                    const body = "const fs=require('node:fs'); const p=process.argv[1]; fs.writeFileSync(p+'.tmp',JSON.stringify({pid:process.pid})); fs.renameSync(p+'.tmp',p); setInterval(()=>{},1000);";
                    child = spawn(process.execPath, ['-e', body, marker + '.child'], { windowsHide: true, stdio: 'ignore', detached: mode === 'detached-tree' });
                    child.on('error', () => process.exit(72));
                }
                fs.writeFileSync(marker + '.tmp', JSON.stringify({pid: process.pid, cwd: process.cwd(), argv, childPid: child?.pid}));
                fs.renameSync(marker + '.tmp', marker);
                setInterval(() => {}, 1000);
                """, new UTF8Encoding(false));
            var jobs = new List<Job>();
            try
            {
                for (var index = 0; index < 2; index++)
                {
                    var name = @"Local\ChipDeck-tests-F06-" + Guid.NewGuid().ToString("N");
                    var job = new Job(name);
                    if (!job.CreatedNew)
                    {
                        job.Dispose();
                        throw new InvalidOperationException("Fixture Job name was already occupied.");
                    }
                    jobs.Add(job);
                    jobNames.Add(name);
                    EnableCrashCleanup(job);
                }
                Jobs = jobs;
            }
            catch
            {
                foreach (var job in jobs) job.Dispose();
                throw;
            }
        }

        private static void EnableCrashCleanup(Job job)
        {
            // This policy belongs only to newly created test Jobs, never production owners.
            Require(job.CreatedNew, "Crash cleanup cannot modify a pre-existing Job.");
            var size = Marshal.SizeOf<Native.ExtendedLimits>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Native.Check(Native.QueryInformationJobObject(job.Handle, 9, buffer, (uint)size, IntPtr.Zero));
                var limits = Marshal.PtrToStructure<Native.ExtendedLimits>(buffer);
                limits.Basic.Flags |= 0x2000;
                Marshal.StructureToPtr(limits, buffer, false);
                Native.Check(Native.SetInformationJobObject(job.Handle, 9, buffer, (uint)size));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        public Job RetainJobObject(int index) => new(jobNames[index], openOnly: true);

        public HostedProcess PrepareCommand(CommandSpec command, string executableDigest)
        {
            var child = HostedProcess.Prepare(command, Directory, Jobs, executableDigest);
            children.Add(child);
            return child;
        }

        public CommandSpec Command(string mode) => new(node, [script, Marker, mode], "exe");

        public HostedProcess Prepare(string mode = "wait", string[]? payload = null, string? digest = null,
            IReadOnlyList<Job>? jobs = null, string? executable = null, string? cwd = null)
        {
            var command = new CommandSpec(executable ?? node, [script, Marker, mode, .. (payload ?? [])], "exe");
            var child = HostedProcess.Prepare(command, cwd ?? Directory, jobs ?? Jobs, digest ?? this.digest);
            children.Add(child);
            return child;
        }

        public JsonDocument WaitForMarker()
        {
            WaitUntil(() => File.Exists(Marker), "Node did not publish its marker within the deadline.");
            return JsonDocument.Parse(File.ReadAllBytes(Marker));
        }

        public int WaitForDescendant()
        {
            WaitUntil(() => File.Exists(ChildMarker), "Node descendant did not become ready within the deadline.");
            using var document = JsonDocument.Parse(File.ReadAllBytes(ChildMarker));
            return document.RootElement.GetProperty("pid").GetInt32();
        }

        public void RecordIdentity(HostedProcess child, Dictionary<string, object?> evidence)
        {
            using var process = Process.GetProcessById(child.ProcessId);
            Require(!process.HasExited, "The expected child already exited.");
            Require(child.CreationTime == process.StartTime.ToUniversalTime().ToFileTimeUtc(), "Child process creation identity differs.");
            foreach (var job in Jobs)
            {
                Native.Check(Native.IsProcessInJob(process.Handle, job.Handle, out var member));
                Require(member, "Actual process handle is outside the supplied Job.");
            }
            evidence["pid"] = child.ProcessId;
            evidence["creationTime"] = child.CreationTime;
            evidence["jobMembers"] = Jobs.Select(job => job.Members()).ToArray();
        }

        public void StopOwnedTree()
        {
            // Every Job handle here was newly created by this fixture. No PID/name-based kill.
            var failures = new List<Exception>();
            foreach (var job in Jobs.Reverse())
            {
                if (job.Handle.IsClosed) continue;
                try { if (job.Members().Length != 0) Native.Check(Native.TerminateJobObject(job.Handle, 1)); }
                catch (Exception error) when (error is not OutOfMemoryException) { failures.Add(error); }
            }
            try { RequireDrained(); }
            catch (Exception error) when (error is not OutOfMemoryException) { failures.Add(error); }
            if (failures.Count != 0) throw new AggregateException("Fixture-owned Job cleanup did not complete.", failures);
        }

        public void RequireDrained()
        {
            var retained = Jobs.Where(job => !job.Handle.IsClosed).ToArray();
            Require(retained.Length != 0, "No retained fixture Job can prove the process tree drained.");
            WaitUntil(() => retained.All(job => job.Members().Length == 0), "Owned Job tree did not drain within the deadline.");
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            var failures = new List<Exception>();
            try { StopOwnedTree(); }
            catch (Exception error) when (error is not OutOfMemoryException) { failures.Add(error); }
            foreach (var child in children)
            {
                try { child.Dispose(); }
                catch (Exception error) when (error is not OutOfMemoryException) { failures.Add(error); }
            }
            foreach (var job in Jobs) job.Dispose();
            if (failures.Count != 0) throw new AggregateException("Fixture cleanup failed.", failures);
        }
    }

    private static void StopLeakedFixtureWorkers(string workerPath)
    {
        var expected = Path.GetFullPath(workerPath);
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(expected)))
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (path is null || !string.Equals(Path.GetFullPath(path), expected, StringComparison.OrdinalIgnoreCase)) continue;
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
            {
            }
            finally { process.Dispose(); }
        }
    }
}
