using AgentLauncher.Host.Protocol;

namespace AgentLauncher.Host;

internal static class HostCommandBoundary
{
    // Last-resort process boundary, not an operation receipt or recovery engine.
    // A failure may follow a committed effect or a partial stdout write. Never
    // retry execution, append replacement JSON, or claim confirmed cancellation.
    internal static int Run(Func<int> command, TextWriter diagnostics)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(diagnostics);
        try { return command(); }
        catch (Exception error) when (!IsFatal(error))
        {
            var code = error is ContractError { Code: "OwnerRecoveryRequired" or "HostAuthorityUnavailable" } known
                ? known.Code : "HostCommandOutcomeUnknown";
            var exit = code == "HostCommandOutcomeUnknown" ? 5 : 4;
            try
            {
                // Exception messages, arbitrary error codes and argv may contain
                // private paths or credentials. Emit only these fixed literals.
                diagnostics.WriteLine(code + ": 命令未能完整返回结果；未自动重试。已有操作请用原操作 ID 查询 authority status，保留现场，不要删除记录或重新提交。");
            }
            catch (Exception diagnosticError) when (!IsFatal(diagnosticError))
            {
                // A disconnected diagnostic consumer cannot change the outcome
                // or justify another write/execution attempt. Keep the exit code.
            }
            return exit;
        }
    }

    private static bool IsFatal(Exception error) => error is OutOfMemoryException or StackOverflowException or AccessViolationException;
}
