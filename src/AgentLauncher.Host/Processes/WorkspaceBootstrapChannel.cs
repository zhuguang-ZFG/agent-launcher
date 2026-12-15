using System.IO.Pipes;
using System.Text.Json;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Host.Transport;
using Microsoft.Win32.SafeHandles;

namespace AgentLauncher.Host.Processes;

internal sealed record ChildStdio(SafePipeHandle Input, SafePipeHandle Output, SafePipeHandle Error,
    IReadOnlyDictionary<string, string> Environment);

/// <summary>Only a prompt and an internal executor call may overlap on the inherited streams.
/// Other commands remain exclusive. The two overlapping calls carry private correlation ids.</summary>
internal sealed class WorkspaceControlExchange(Stream input, Stream output)
{
    private readonly SemaphoreSlim commands = new(1);
    private readonly SemaphoreSlim executor = new(1);
    private readonly SemaphoreSlim writes = new(1);
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> pending = new();
    private bool failed;

    internal async Task<JsonElement> SendAsync<T>(T request)
    {
        var command = JsonSerializer.SerializeToElement(request, AuthorityJson.Options);
        var name = command.ValueKind == JsonValueKind.Object && command.TryGetProperty("name", out var field) &&
            field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        var callback = name == "executor.internal";
        var prompt = name == "session.prompt";
        var id = callback || prompt ? Guid.NewGuid().ToString("N") : "";
        var bytes = id.Length == 0 ? JsonSerializer.SerializeToUtf8Bytes(command, AuthorityJson.Options)
            : JsonSerializer.SerializeToUtf8Bytes(new { controlId = id, command }, AuthorityJson.Options);
        if (bytes.Length > WireJson.MaxFrameBytes) throw new ContractError("FrameTooLarge");
        if (!callback) await commands.WaitAsync().ConfigureAwait(false);
        if (!prompt) await executor.WaitAsync().ConfigureAwait(false);
        try
        {
            using var deadline = new CancellationTokenSource(prompt ? AuthorityPipeServer.PromptTimeout : TimeSpan.FromSeconds(4));
            var token = deadline.Token;
            var slot = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            await writes.WaitAsync(token).ConfigureAwait(false);
            try
            {
                lock (pending)
                {
                    if (failed) throw new IOException("Workspace control closed");
                    pending.Add(id, slot);
                    if (pending.Count == 1) _ = Task.Run(ReadRepliesAsync);
                }
                await AuthorityPipeFrame.WriteAsync(input, bytes, token, WireJson.MaxFrameBytes).WaitAsync(token).ConfigureAwait(false);
            }
            finally { writes.Release(); }
            return await slot.Task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            Fail();
            throw new IOException("Workspace control exchange failed", error);
        }
        finally
        {
            if (!prompt) executor.Release();
            if (!callback) commands.Release();
        }
    }

    private async Task ReadRepliesAsync()
    {
        try
        {
            for (;;)
            {
                var bytes = await AuthorityPipeFrame.ReadAsync(output, CancellationToken.None, WireJson.MaxFrameBytes).ConfigureAwait(false);
                var reply = WireJson.Parse(bytes);
                var id = "";
                if (reply.TryGetProperty("controlId", out var field))
                {
                    if (field.GetString() is not { Length: 32 } value || reply.EnumerateObject().Count() != 2 ||
                        !reply.TryGetProperty("reply", out var inner)) throw new ContractError("InvalidContract");
                    id = value;
                    reply = inner;
                }
                lock (pending)
                {
                    if (!pending.Remove(id, out var slot)) throw new ContractError("InvalidContract");
                    slot.SetResult(reply);
                    if (pending.Count == 0) return;
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { Fail(); }
    }

    private void Fail()
    {
        lock (pending)
        {
            failed = true;
            foreach (var slot in pending.Values) slot.TrySetCanceled();
            pending.Clear();
        }
    }
}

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
