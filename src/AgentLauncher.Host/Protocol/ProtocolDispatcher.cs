using System.Text;
using System.Text.Json;

namespace AgentLauncher.Host.Protocol;

public sealed class ProtocolDispatcher(ContractRegistry registry, TextWriter output, TextWriter diagnostics)
{
    public const int MaxPendingControlRequests = 32;

    private readonly SemaphoreSlim requests = new(MaxPendingControlRequests, MaxPendingControlRequests);
    private readonly SemaphoreSlim writes = new(1, 1);

    public bool Dispatch(string name, ReadOnlyMemory<byte> frame, Func<JsonElement, JsonElement> callback) =>
        DispatchAsync(name, frame, value => ValueTask.FromResult(callback(value))).AsTask().GetAwaiter().GetResult();

    public ValueTask<bool> DispatchCommandAsync(ReadOnlyMemory<byte> frame, BootstrapAgreement agreement,
        IReadOnlyDictionary<string, string> registeredPayloadContracts, Func<CommandEnvelope, ValueTask<JsonElement>> callback) =>
        DispatchAsync("CommandEnvelope", frame, value =>
        {
            var command = CommandEnvelope.Read(value);
            if (command.ProtocolVersion != agreement.ProtocolVersion || command.NegotiationDigest != agreement.NegotiationDigest)
                throw new ContractError("CapabilityNegotiationFailed");
            if (!registeredPayloadContracts.TryGetValue(command.Name, out var payloadContract))
                throw new ContractError("UnknownCommand");
            registry.Validate(payloadContract, command.Payload);
            return callback(command);
        });

    public async ValueTask<bool> DispatchAsync(
        string name, ReadOnlyMemory<byte> frame, Func<JsonElement, ValueTask<JsonElement>> callback)
    {
        // Keep each dispatcher scoped to one connection. A pending slot lasts through the response write.
        var admitted = false;
        try
        {
            var value = registry.Decode(name, frame.Span);
            admitted = requests.Wait(0);
            if (!admitted)
                throw new ContractError("ResourceBusy");
            var response = await callback(value).ConfigureAwait(false);
            if (response.ValueKind != JsonValueKind.Undefined)
            {
                var responseBytes = WireJson.Canonicalize(Encoding.UTF8.GetBytes(response.GetRawText()));
                if (responseBytes.Length > WireJson.MaxFrameBytes)
                    throw new ContractError("FrameTooLarge");
                await WriteLine(output, Encoding.UTF8.GetString(responseBytes)).ConfigureAwait(false);
            }
            return true;
        }
        catch (ContractError error)
        {
            await WriteLine(diagnostics, error.Code).ConfigureAwait(false);
            return false;
        }
        finally
        {
            if (admitted)
                requests.Release();
        }
    }

    private async Task WriteLine(TextWriter writer, string text)
    {
        await writes.WaitAsync().ConfigureAwait(false);
        try
        {
            await writer.WriteLineAsync(text).ConfigureAwait(false);
        }
        finally
        {
            writes.Release();
        }
    }
}
