using System.IO.Pipes;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Processes;

internal sealed record ChildStdio(SafePipeHandle Input, SafePipeHandle Output, SafePipeHandle Error,
    IReadOnlyDictionary<string, string> Environment);

/// <summary>Private parent-child channel; the child endpoints are inherited only by the suspended owned process.</summary>
internal sealed class WorkspaceBootstrapChannel : IDisposable
{
    private readonly AnonymousPipeServerStream input;
    private readonly AnonymousPipeServerStream output;
    private readonly AnonymousPipeServerStream error;

    private readonly IReadOnlyDictionary<string, string> environment;

    internal WorkspaceBootstrapChannel(IReadOnlyDictionary<string, string>? extraEnvironment = null)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = Path.GetDirectoryName(System.Environment.SystemDirectory)!,
        };
        foreach (var pair in extraEnvironment ?? new Dictionary<string, string>())
        {
            if (string.IsNullOrEmpty(pair.Key) || pair.Key.Contains('=') || pair.Value.Contains('\0'))
                throw new ArgumentException("环境变量含非法字符。", nameof(extraEnvironment));
            merged[pair.Key] = pair.Value;
        }
        environment = merged;
        input = new(PipeDirection.Out, HandleInheritability.Inheritable);
        try
        {
            output = new(PipeDirection.In, HandleInheritability.Inheritable);
            try { error = new(PipeDirection.In, HandleInheritability.Inheritable); }
            catch { output.Dispose(); throw; }
        }
        catch { input.Dispose(); throw; }
    }

    internal ChildStdio ChildHandles => new(input.ClientSafePipeHandle, output.ClientSafePipeHandle, error.ClientSafePipeHandle,
        environment);
    internal Stream ToChild => input;
    internal Stream FromChild => output;
    internal Stream StandardError => error;

    internal void ReleaseChildHandles()
    {
        input.DisposeLocalCopyOfClientHandle();
        output.DisposeLocalCopyOfClientHandle();
        error.DisposeLocalCopyOfClientHandle();
    }

    public void Dispose()
    {
        input.Dispose();
        output.Dispose();
        error.Dispose();
    }
}
