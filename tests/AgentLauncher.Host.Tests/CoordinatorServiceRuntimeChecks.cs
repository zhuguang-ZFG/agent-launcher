using System.Reflection;
using System.Security.AccessControl;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Tests;

internal static class CoordinatorServiceRuntimeChecks
{
    internal static IReadOnlyList<OwnershipCheckResult> Run(string schemaDirectory)
    {
        var results = new List<OwnershipCheckResult>();
        Check("F06 coordinator service can query itself without SCM mutation rights", evidence =>
        {
            var descriptor = new RawSecurityDescriptor(CoordinatorServiceInstallation.ServiceSecurityDescriptorSddl);
            var sid = AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName);
            var rules = descriptor.DiscretionaryAcl!.Cast<GenericAce>().OfType<CommonAce>()
                .Where(ace => ace.SecurityIdentifier.Value == sid).ToArray();
            Require(rules.Length == 1 && rules[0].AceFlags == AceFlags.None &&
                rules[0].AceQualifier == AceQualifier.AccessAllowed && unchecked((uint)rules[0].AccessMask) == 0x20005,
                "The fixed service lacks QUERY_CONFIG, QUERY_STATUS and READ_CONTROL, or received mutation rights.");
            evidence["serviceAccessMask"] = "0x20005";
            evidence["nativeServiceMutation"] = false;
        });
        Check("F06 coordinator proof rejects changed fixed SCM configuration before process inspection", evidence =>
        {
            var spec = CoordinatorServiceInstallation.BuildSpec(new string('b', 64));
            var observed = new ServiceObservation("running")
            {
                CurrentState = 4, ProcessId = 1, AccountName = spec.AccountName, ServiceSidType = 3,
                ImagePath = spec.ImagePath, StartType = 2, ServiceType = 0x10, ErrorControl = 1,
                DisplayName = spec.ServiceName, TagId = 0, Dependencies = [],
                SecurityDescriptorSddl = CoordinatorServiceInstallation.ServiceSecurityDescriptorSddl,
            };
            var validate = typeof(CoordinatorServiceProcessProof).GetMethod("VerifyService", BindingFlags.NonPublic | BindingFlags.Static)!;
            Verify(observed);
            Verify(observed with { LoadOrderGroup = "" });
            foreach (var changed in new[]
            {
                observed with { ErrorControl = 0 }, observed with { DisplayName = "other" },
                observed with { TagId = 1 }, observed with { Dependencies = ["foreign"] },
                observed with { LoadOrderGroup = "foreign" }, observed with { ServiceSidType = 1 },
                observed with { ImagePath = spec.ImagePath + " --alternate" },
            })
            {
                try { Verify(changed); }
                catch (ContractError) { continue; }
                throw new InvalidOperationException("A changed SCM configuration passed process-proof prevalidation.");
            }
            evidence["configurationChangesRefused"] = 7;
            evidence["nativeProcessProofIssued"] = false;

            void Verify(ServiceObservation value)
            {
                try { validate.Invoke(null, [value]); }
                catch (TargetInvocationException error) when (error.InnerException is ContractError contract) { throw contract; }
            }
        });
        Check("F06 coordinator service query descriptor refuses additional rights principals and inheritance", evidence =>
        {
            var expected = CoordinatorServiceInstallation.ServiceSecurityDescriptorSddl;
            Require(CoordinatorServiceInstallation.HasExactServiceSecurityDescriptor(expected), "The fixed descriptor was rejected.");
            foreach (var extraRight in new[] { 0x10, 0x20, 0x10000, 0x40000, 0x80000, 0x10000000 })
            {
                var descriptor = new RawSecurityDescriptor(expected);
                var acl = descriptor.DiscretionaryAcl!;
                var query = (CommonAce)acl[2];
                acl[2] = new CommonAce(query.AceFlags, query.AceQualifier, query.AccessMask | extraRight, query.SecurityIdentifier, false, null);
                Require(!CoordinatorServiceInstallation.HasExactServiceSecurityDescriptor(descriptor.GetSddlForm(AccessControlSections.All)),
                    "The service received an additional mutation right.");
            }
            var inherited = new RawSecurityDescriptor(expected);
            var rule = (CommonAce)inherited.DiscretionaryAcl![2];
            inherited.DiscretionaryAcl[2] = new CommonAce(AceFlags.Inherited, rule.AceQualifier, rule.AccessMask, rule.SecurityIdentifier, false, null);
            Require(!CoordinatorServiceInstallation.HasExactServiceSecurityDescriptor(inherited.GetSddlForm(AccessControlSections.All)),
                "An inherited service ACE was accepted.");
            evidence["mutationMasksRefused"] = 6;
            evidence["inheritedRuleRefused"] = true;
        });
        Check("F06 coordinator embeds exact protocol schemas without loose runtime files", evidence =>
        {
            var assembly = typeof(ContractRegistry).Assembly;
            const string prefix = "ChipDeck.Contracts.";
            var resources = assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            var files = Directory.GetFiles(schemaDirectory, "*.json");
            Require(resources.Length == files.Length && files.Length > 0, "The Host does not embed the complete schema inventory.");
            foreach (var path in files)
            {
                using var stream = assembly.GetManifestResourceStream(prefix + Path.GetFileName(path)) ??
                    throw new InvalidOperationException("An embedded schema is missing.");
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                Require(bytes.ToArray().SequenceEqual(File.ReadAllBytes(path)), "An embedded schema differs from its source bytes.");
            }
            var loader = typeof(ContractRegistry).GetMethod("LoadEmbedded", BindingFlags.Public | BindingFlags.Static) ??
                throw new InvalidOperationException("The fixed embedded registry loader is unavailable.");
            var embedded = (ContractRegistry)loader.Invoke(null, null)!;
            var disk = ContractRegistry.Load(schemaDirectory);
            foreach (var name in new[] { "HostAuthorityDescriptor", "ProcessIdentity", "RootOwnerBinding", "SharedResourceClaim" })
                Require(embedded.SchemaDigest(name) == disk.SchemaDigest(name), "Embedded schema changed a public contract digest.");
            evidence["resourceCount"] = resources.Length;
            evidence["looseSchemaFilesRequired"] = false;
        });
        Check("F06 provisioning receipt distinguishes payload manifest and executable digests", evidence =>
        {
            var exeDigest = new string('a', 64);
            var payloadDigest = new string('b', 64);
            var process = NativeIdentity.Current() with
            {
                UserSid = AuthorityPlanning.ServiceSid(AuthorityPlanning.ServiceName),
                Identity = NativeIdentity.Current().Identity with { ExecutableDigest = exeDigest },
            };
            var id = Guid.NewGuid().ToString("D");
            var stage = new ProvisioningPayloadStageReceipt(1, id, id, payloadDigest, payloadDigest, payloadDigest,
                payloadDigest, "store", "bin", "target", "manifest", payloadDigest, 1, 1);
            var intent = new MachineProvisioningIntent(2, id, id, payloadDigest, payloadDigest, 8, "provisioned", null!,
                "store", "lock", id, id, NativeIdentity.Current(), payloadDigest, stage, payloadDigest);
            var receipt = new ProvisioningReceipt(1, id, id, payloadDigest, payloadDigest, payloadDigest, id, id,
                "store", "lock", payloadDigest, payloadDigest, payloadDigest, payloadDigest, process,
                "2026-12-07T00:00:00.000Z", "fixed-service-running-identity-verified");
            ValidateReceipt(intent, receipt);
            foreach (var changed in new[]
            {
                receipt with { PayloadDigest = exeDigest },
                receipt with { CanonicalManifestDigest = exeDigest },
                receipt with { ServiceProcess = process with { Identity = process.Identity with { ExecutableDigest = "invalid" } } },
                receipt with { ServiceProcess = process with { UserSid = NativeIdentity.Current().UserSid } },
                receipt with { PlanDigest = exeDigest },
                receipt with { HandoffNonce = exeDigest },
            })
            {
                try { ValidateReceipt(intent, changed); }
                catch (ContractError) { continue; }
                throw new InvalidOperationException("A changed receipt binding was accepted.");
            }
            evidence["fixtureKind"] = "synthetic-receipt-validation-only";
            evidence["payloadManifestDigest"] = payloadDigest;
            evidence["executableDigest"] = exeDigest;
            evidence["nativeServiceProofOrDeployment"] = false;
        });
        return results;

        void Check(string name, Action<Dictionary<string, object?>> body)
        {
            var evidence = new Dictionary<string, object?>();
            try { body(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private static void ValidateReceipt(MachineProvisioningIntent intent, ProvisioningReceipt receipt)
    {
        var validate = typeof(HostAuthority).GetMethod("ValidateProvisioningReceipt", BindingFlags.NonPublic | BindingFlags.Static)!;
        try { validate.Invoke(null, [intent, receipt]); }
        catch (TargetInvocationException error) when (error.InnerException is ContractError contract) { throw contract; }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
