using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host.Tests;

internal static class HostCommandBoundaryChecks
{
    internal static IReadOnlyList<OwnershipCheckResult> Run()
    {
        var results = new List<OwnershipCheckResult>();
        Check("F06 command boundary preserves normal exits without extra diagnostics", () =>
        {
            foreach (var expected in new[] { 0, 1, 2, 3, 4, 5, 20, 130 })
            {
                using var output = new StringWriter();
                var calls = 0;
                var actual = HostCommandBoundary.Run(() => { calls++; return expected; }, output);
                Require(actual == expected && calls == 1 && output.ToString().Length == 0, "Normal exit or output changed.");
            }
        });
        Check("F06 command boundary contains ordinary faults without disclosure or replay", () =>
        {
            const string secret = "PRIVATE-PATH-TOKEN-DO-NOT-PRINT";
            Exception[] errors = [new IOException(secret), new UnauthorizedAccessException(secret),
                new InvalidOperationException(secret), new ArgumentException(secret), new OperationCanceledException(secret),
                new ContractError(secret, secret)];
            foreach (var error in errors)
            {
                using var output = new StringWriter();
                var effects = 0;
                var exit = HostCommandBoundary.Run(() => { effects++; throw error; }, output);
                var text = output.ToString();
                Require(exit == 5 && effects == 1, "An unknown command outcome was retried or reported as confirmed failure/cancellation.");
                Require(text.StartsWith("HostCommandOutcomeUnknown:", StringComparison.Ordinal) && text.Contains("status", StringComparison.Ordinal) &&
                    !text.Contains(secret, StringComparison.Ordinal) && !text.Contains(error.GetType().FullName!, StringComparison.Ordinal),
                    "Diagnostics leaked raw error data or omitted the recovery instruction.");
            }
        });
        Check("F06 command boundary preserves known recovery refusal without raw details", () =>
        {
            foreach (var code in new[] { "OwnerRecoveryRequired", "HostAuthorityUnavailable" })
            {
                using var output = new StringWriter();
                var calls = 0;
                var exit = HostCommandBoundary.Run(() => { calls++; throw new ContractError(code, "PRIVATE-DETAIL"); }, output);
                Require(exit == 4 && calls == 1 && output.ToString().StartsWith(code + ":", StringComparison.Ordinal) &&
                    !output.ToString().Contains("PRIVATE-DETAIL", StringComparison.Ordinal), "A known refusal lost its stable classification or leaked details.");
            }
        });
        Check("F06 command boundary broken diagnostics never retries the command", () =>
        {
            using var output = new BrokenWriter();
            var calls = 0;
            var exit = HostCommandBoundary.Run(() => { calls++; throw new IOException("PRIVATE-DETAIL"); }, output);
            Require(exit == 5 && calls == 1 && output.Writes == 1, "A broken error stream escaped, retried output or replayed execution.");
        });
        Check("F06 command boundary propagates fatal memory faults after cleanup", () =>
        {
            var failure = new OutOfMemoryException("fixture");
            var cleaned = false;
            using var output = new StringWriter();
            try
            {
                HostCommandBoundary.Run(() => { try { throw failure; } finally { cleaned = true; } }, output);
                throw new InvalidOperationException("Fatal allocation failure was swallowed.");
            }
            catch (OutOfMemoryException error)
            {
                Require(ReferenceEquals(error, failure) && cleaned && output.ToString().Length == 0,
                    "Fatal fault identity, cleanup or diagnostic behavior changed.");
            }
        });
        return results;

        void Check(string name, Action body)
        {
            try { body(); results.Add(new(name, true, null, new Dictionary<string, object?> { ["fixtureKind"] = "command-fault-injection" })); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { results.Add(new(name, false, error.GetType().Name, new Dictionary<string, object?>())); }
        }
    }

    private sealed class BrokenWriter : StringWriter
    {
        internal int Writes { get; private set; }
        public override void WriteLine(string? value) { Writes++; throw new IOException("closed diagnostic pipe"); }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
