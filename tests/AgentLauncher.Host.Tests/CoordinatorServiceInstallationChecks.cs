using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Host.Authority;

namespace AgentLauncher.Host.Tests;

internal static class CoordinatorServiceInstallationChecks
{
    internal static IReadOnlyList<OwnershipCheckResult> Run(string scratch)
    {
        var results = new List<OwnershipCheckResult>();
        Check("F06 SCM install uses fixed service configuration and quoted digest image path", evidence =>
        {
            const string digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            var spec = CoordinatorServiceInstallation.BuildSpec(digest);
            var serviceDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "ChipDeck.Coordinator.v1");
            var image = Path.Combine(serviceDirectory, "bin", digest, "AgentLauncher.Host.exe");
            var expectedImagePath = "\"" + image + "\" authority serve";

            Require(spec.ServiceName == "ChipDeck.Coordinator.v1", "The service name is not fixed.");
            Require(spec.AccountName == @"NT SERVICE\ChipDeck.Coordinator.v1", "The virtual service account is not fixed.");
            Require(spec.ServiceSid == ServiceSid(spec.ServiceName), "The service SID does not match the fixed service name.");
            Require(spec.ServiceSidType == 3, "The service SID type is not restricted.");
            Require(spec.ServiceType == 0x10 && spec.StartType == 2 && spec.ErrorControl == 1,
                "The service type, automatic start mode, or error control changed.");
            Require(spec.ImagePath == expectedImagePath, "The image path does not quote the fixed digest directory and exact serve arguments.");
            var descriptor = new RawSecurityDescriptor(CoordinatorServiceInstallation.ServiceSecurityDescriptorSddl);
            var acl = descriptor.DiscretionaryAcl ?? throw new InvalidOperationException("The service DACL is missing.");
            var serviceAces = acl.Cast<GenericAce>().OfType<CommonAce>().ToArray();
            var servicePrincipals = serviceAces.Select(ace => ace.SecurityIdentifier.Value).Order(StringComparer.Ordinal).ToArray();
            Require(descriptor.Owner?.Value == "S-1-5-18" && descriptor.Group?.Value == "S-1-5-18" &&
                (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0 && acl.Count == 4 && serviceAces.Length == 4 &&
                serviceAces.All(ace => !ace.IsCallback && ace.AceQualifier == AceQualifier.AccessAllowed &&
                    ace.AceFlags == AceFlags.None && unchecked((uint)ace.AccessMask) ==
                        (ace.SecurityIdentifier.Value == spec.ServiceSid || ace.SecurityIdentifier.Value == "S-1-5-11"
                            ? 0x00020005u : 0x000F01FFu)) &&
                servicePrincipals.SequenceEqual(new[] { "S-1-5-11", "S-1-5-18", "S-1-5-32-544", spec.ServiceSid }.Order(StringComparer.Ordinal)),
                "The descriptor must permit fixed-service and authenticated-user read-only query while reserving mutation to SYSTEM/Administrators.");
            evidence["serviceSecurityDescriptorSddl"] = CoordinatorServiceInstallation.ServiceSecurityDescriptorSddl;
            evidence["syntheticDigest"] = digest;
            evidence["spec"] = spec;
            evidence["nativeServiceMutationAttempted"] = false;
        });

        Check("F06 SCM install rejects digest and image path injection", evidence =>
        {
            var invalidDigests = new[]
            {
                "",
                new string('a', 63),
                new string('A', 64),
                new string('g', 64),
                "../" + new string('a', 61),
                new string('a', 64) + "\\..\\other",
                new string('a', 64) + "\" --delete-service",
            };
            foreach (var digest in invalidDigests)
                ExpectInvalid(() => CoordinatorServiceInstallation.BuildSpec(digest));

            evidence["rejectedInputs"] = invalidDigests;
            evidence["nativeServiceMutationAttempted"] = false;
        });

        Check("F06 SCM install gates handoff on flushed intent registration and lock release", evidence =>
        {
            var rejected = 0;
            for (var flags = 0; flags < 8; flags++)
            {
                var intentFlushed = (flags & 1) != 0;
                var serviceRegistered = (flags & 2) != 0;
                var helperLockReleased = (flags & 4) != 0;
                var expected = intentFlushed && serviceRegistered && helperLockReleased;
                var actual = CoordinatorServiceInstallation.ValidateHandoffOrder(intentFlushed, serviceRegistered, helperLockReleased);
                Require(actual == expected, $"Handoff guard returned {actual} for state {flags}.");
                if (!actual) rejected++;
            }

            Require(rejected == 7, "The order guard did not reject every incomplete handoff state.");
            evidence["truthTableStates"] = 8;
            evidence["rejectedIncompleteStates"] = rejected;
            evidence["syntheticOnly"] = true;
        });

        Check("F06 SCM install maps absence deletion existing and access errors without repairing services", evidence =>
        {
            var expected = new Dictionary<uint, string>
            {
                [1060] = "ServiceAbsent",
                [1072] = "ServiceMarkedForDelete",
                [1073] = "ServiceAlreadyExists",
                [5] = "AccessDenied",
                [12345] = "Win32:12345",
            };
            foreach (var pair in expected)
            {
                var actual = CoordinatorServiceInstallation.TranslateNativeError(pair.Key);
                Require(actual == pair.Value, $"SCM error {pair.Key} mapped to {actual}, expected {pair.Value}.");
                evidence[pair.Key.ToString(System.Globalization.CultureInfo.InvariantCulture)] = actual;
            }

            Require(CoordinatorServiceInstallation.TranslateNativeError(1073) != "ServiceAbsent",
                "An existing service was treated as absent.");
            evidence["existingServiceRepaired"] = false;
            evidence["nativeServiceMutationAttempted"] = false;
        });

        return results;

        void Check(string name, Action<Dictionary<string, object?>> action)
        {
            var evidence = new Dictionary<string, object?>
            {
                ["syntheticSoftwareEvidence"] = true,
                ["nativeServiceMutationAttempted"] = false,
            };
            try { action(evidence); results.Add(new(name, true, null, evidence)); }
            catch (Exception error) when (error is not OutOfMemoryException) { results.Add(new(name, false, error.ToString(), evidence)); }
        }
    }

    private static string ServiceSid(string serviceName)
    {
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes(serviceName.ToUpperInvariant()));
        return "S-1-5-80-" + string.Join("-", Enumerable.Range(0, 5).Select(index =>
            BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(index * 4, 4)).ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    private static void ExpectInvalid(Action action)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("An invalid digest or injected image path was accepted.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
