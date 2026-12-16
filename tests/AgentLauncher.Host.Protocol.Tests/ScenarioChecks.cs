using System.Text;
using System.Text.Json;
using AgentLauncher.Host.Protocol;

internal static class ScenarioChecks
{
    internal static void Run(ContractRegistry registry, string kind, JsonElement scenario)
    {
        if (kind == "session")
        {
            Session(registry, scenario);
            return;
        }
        RunWithExpectedError(scenario, () =>
        {
            switch (kind)
            {
                case "compatibility": Compatibility(registry, scenario); break;
                case "input-admission": InputAdmission(scenario); break;
                case "input-sync": InputSync(registry, scenario); break;
                case "terminal": Terminal(registry, scenario); break;
                case "terminal-settlement": TerminalSettlement(registry, scenario); break;
                case "terminal-transfer": TerminalTransfer(registry, scenario); break;
                default: throw new InvalidOperationException($"Unknown scenario kind {kind}");
            }
        });
    }

    private static void Compatibility(ContractRegistry registry, JsonElement scenario)
    {
        var client = scenario.GetProperty("client");
        var host = scenario.GetProperty("host");
        var agreement = CompatibilityChecks.Negotiate(registry, client, host);
        Require(agreement.Contracts.SequenceEqual(Contracts.Read<ApiContractRef[]>(scenario.GetProperty("contracts"))),
            "Negotiated contract intersection differs");
        CompatibilityChecks.VerifyAgreement(registry, client, host, Contracts.ToJson(agreement));
        ExpectError("CapabilityNegotiationFailed", () => CompatibilityChecks.VerifyAgreement(registry, client, host,
            Contracts.ToJson(agreement with { NegotiationDigest = new('0', 64) })));
        CompatibilityChecks.VerifyUpgrade(registry, agreement.Contracts, agreement.Contracts);
        ExpectError("CapabilityNegotiationFailed", () => CompatibilityChecks.VerifyUpgrade(registry, agreement.Contracts, []));

        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var dispatcher = new ProtocolDispatcher(registry, output, diagnostics);
        var calls = 0;
        var command = new CommandEnvelope(1, agreement.NegotiationDigest,
            "00000000-0000-0000-0000-000000000001", "00000000-0000-0000-0000-000000000002",
            null, null, null, "test.read", JsonSerializer.SerializeToElement(new string('a', 64)));
        var registered = new Dictionary<string, string>(StringComparer.Ordinal) { ["test.read"] = "Sha256" };
        bool Dispatch(CommandEnvelope request) => dispatcher.DispatchCommandAsync(Bytes(Contracts.ToJson(request)),
            agreement, registered, _ =>
            {
                calls++;
                return ValueTask.FromResult(request.Payload);
            }).AsTask().GetAwaiter().GetResult();
        Require(!Dispatch(command with { NegotiationDigest = new('0', 64) }), "Unbound command dispatched");
        Require(!Dispatch(command with { Name = "test.unknown" }), "Unknown command dispatched");
        Require(!Dispatch(command with { Payload = JsonSerializer.SerializeToElement(123) }), "Invalid domain payload dispatched");
        Require(calls == 0 && output.ToString().Length == 0, "Rejected command produced protocol output");
        Require(diagnostics.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .SequenceEqual(["CapabilityNegotiationFailed", "UnknownCommand", "InvalidContract"]), "Wrong command rejection diagnostic");
        Require(Dispatch(command) && calls == 1, "Valid negotiated command rejected");
    }

    private static void InputAdmission(JsonElement scenario)
    {
        var state = Contracts.Read<PromptAdmissionState>(scenario.GetProperty("state"));
        var request = Contracts.Read<PromptAdmissionRequest>(scenario.GetProperty("request"));
        var previous = scenario.Has("previous") ? Contracts.Read<FrozenPromptRequest>(scenario.GetProperty("previous")) : null;
        Require(InputAdmissionChecks.CheckP1Prompt(state, request, previous) == scenario.Text("result"), "Prompt decision differs");
    }

    private static void Terminal(ContractRegistry registry, JsonElement scenario)
    {
        var state = Contracts.Read<TerminalControlState>(scenario.GetProperty("state"));
        var clientId = scenario.GetProperty("clientId").GetString()!;
        if (scenario.Has("resize"))
        {
            TerminalChecks.CheckResize(registry, state, clientId, scenario.GetProperty("resize"));
        }
        else if (scenario.Has("result"))
        {
            const string operationId = "00000000-0000-0000-0000-000000000050";
            var request = scenario.GetProperty("write");
            var reserved = TerminalChecks.ReserveWrite(registry, state, clientId, operationId, request);
            var write = Contracts.Read<TerminalWriteRequest>(request);
            var result = Contracts.Read<TerminalWriteResult>(scenario.GetProperty("result"));
            var settlement = new TerminalWriteSettlement(write.Target, write.WriterLeaseId, write.WriterLeaseEpoch,
                operationId, write.InputSequence, write.BytesDigest, result);
            var next = TerminalChecks.RecordWrite(registry, reserved, Contracts.ToJson(settlement));
            Require(next.InputFrozen == scenario.GetProperty("frozen").GetBoolean(), "PTY write freeze state differs");
            Require(next.LastInputSequence == scenario.GetProperty("write").Integer("inputSequence"), "PTY sequence failed to advance");
        }
        else
        {
            TerminalChecks.CheckWrite(registry, state, clientId, scenario.GetProperty("write"));
        }
    }

    private static void TerminalTransfer(ContractRegistry registry, JsonElement scenario)
    {
        var next = TerminalChecks.TransferWriter(registry, scenario.GetProperty("snapshot"), scenario.GetProperty("request"));
        var expected = Contracts.Read<TerminalSnapshot>(scenario.GetProperty("expected"));
        Require(next == expected, "Writer transfer changed terminal identity, bounds, or freeze state");
    }

    private static void TerminalSettlement(ContractRegistry registry, JsonElement scenario)
    {
        var state = Contracts.Read<TerminalControlState>(scenario.GetProperty("state"));
        var clientId = scenario.Text("clientId")!;
        var request = scenario.GetProperty("write");
        var operationId = scenario.Text("operationId")!;
        var reserved = TerminalChecks.ReserveWrite(registry, state, clientId, operationId, request);
        Require(reserved.LastInputSequence == request.Integer("inputSequence"), "Write reservation did not advance sequence");
        var another = Contracts.Read<TerminalWriteRequest>(request) with { InputSequence = reserved.LastInputSequence + 1 };
        ExpectError("ResourceBusy", () => TerminalChecks.CheckWrite(registry, reserved, clientId, Contracts.ToJson(another)));

        var transfer = scenario.Field("transfer");
        var live = reserved;
        if (scenario.Has("transfer"))
        {
            var transferred = TerminalChecks.TransferWriter(registry, transfer.GetProperty("snapshot"), transfer.GetProperty("request"));
            live = reserved with { WriterLease = transferred.WriterLease };
        }

        var settlement = scenario.GetProperty("settlement");
        var next = TerminalChecks.RecordWrite(registry, live, settlement);
        Require(next.PendingWrite is null && next.LastInputSequence == reserved.LastInputSequence &&
            next.InputFrozen == scenario.GetProperty("frozen").GetBoolean() && next.WriterLease == live.WriterLease,
            "Settling changed the reserved sequence, lost the current writer, or left incorrect pending or frozen state");
        ExpectError("OperationConflict", () => TerminalChecks.RecordWrite(registry, next, settlement));
    }

    private static void InputSync(ContractRegistry registry, JsonElement scenario)
    {
        var snapshot = Bytes(scenario.GetProperty("snapshot"));
        var frame = Bytes(scenario.GetProperty("event"));
        var receiver = new SessionReceiver(registry, snapshot);
        Require(receiver.InputAccepting, "Initial snapshot must allow input");
        ExpectError("CursorExpired", () => SessionReducer.Reduce(registry, receiver.Snapshot, frame));
        ExpectError("CursorExpired", () => receiver.Receive(frame));
        Require(receiver.ConnectionState == "resyncing" && !receiver.InputAccepting, "Input stayed enabled after invalidation");
        Require(receiver.ReceivedCursor == EventCursor.Read(scenario.GetProperty("event")), "Invalidation cursor was not recorded");
        foreach (var candidate in scenario.GetProperty("candidates").EnumerateArray())
        {
            var raw = Bytes(candidate.GetProperty("snapshot"));
            var previous = receiver.Snapshot;
            var connection = receiver.ConnectionState;
            var inputAccepting = receiver.InputAccepting;
            RunWithExpectedError(candidate, () => receiver.Install(raw));
            if (candidate.Has("error"))
                Require(ReferenceEquals(previous, receiver.Snapshot) && receiver.ConnectionState == connection &&
                    receiver.InputAccepting == inputAccepting, "Stale install changed input or connection state");
            else
            {
                Require(receiver.ConnectionState == "connected", "Authoritative install did not resume the stream");
                Require(receiver.InputAccepting == candidate.GetProperty("snapshot").GetProperty("inputAccepting").GetBoolean(),
                    "Authoritative input state differs");
            }
        }
    }

    private static void Session(ContractRegistry registry, JsonElement scenario)
    {
        var receiver = new SessionReceiver(registry, Bytes(scenario.GetProperty("snapshot")));
        foreach (var step in scenario.GetProperty("steps").EnumerateArray())
        {
            RunWithExpectedError(step, () =>
            {
                Require(receiver.Receive(Bytes(step.GetProperty("event"))) == step.Text("result"), "Event application differs");
            });
            if (step.Has("revision"))
                Require(receiver.Snapshot.Revision == step.Integer("revision"), "Projected revision differs");
            Require(receiver.Snapshot.Phase == step.Text("phase"), "Phase differs");
            Require(receiver.Snapshot.AttemptId == step.Text("attemptId"), "Attempt differs");
            Require(receiver.Snapshot.Cursor.Sequence == step.Integer("sequence"), "Projected sequence differs");
            Require(receiver.ReceivedCursor.Sequence == step.Integer("received"), "Receive sequence differs");
            Require(receiver.ConnectionState == (step.Text("error") is null ? "connected" : "resyncing"), "Connection state differs");
        }
        if (scenario.Text("id") == "old-attempt-cannot-block-current-stream")
            CheckSessionHandoff(registry, scenario);
    }

    private static void CheckSessionHandoff(ContractRegistry registry, JsonElement scenario)
    {
        var initialJson = Bytes(scenario.GetProperty("snapshot"));
        var initial = Contracts.DecodeSnapshot(registry, initialJson);
        var steps = scenario.GetProperty("steps").EnumerateArray().Select(step => step.GetProperty("event")).ToArray();
        var reduced = steps.Aggregate(initial, (snapshot, step) => SessionReducer.Reduce(registry, snapshot, Bytes(step)));
        Require(reduced.TerminalReceipts.Items.Single().State == "succeeded", "Pure reducer lost a valid current-attempt receipt");

        var receiver = new SessionReceiver(registry, initialJson);
        receiver.Receive(Bytes(steps[0]));
        receiver.Disconnect();
        receiver.Install(Bytes(Contracts.ToJson(receiver.Snapshot)));
        var oldAttempt = receiver.Snapshot with { AttemptId = initial.AttemptId };
        ExpectError("CursorExpired", () => receiver.Install(Bytes(Contracts.ToJson(oldAttempt))));
        var staleAuthority = Contracts.Read<EventEnvelope>(steps[0]) with
        {
            EventId = steps[1].Text("eventId")!,
            Sequence = steps[1].Integer("sequence"),
            AttemptId = initial.AttemptId,
            Payload = JsonSerializer.SerializeToElement(new { revision = receiver.Snapshot.Revision + 1, phase = "idle" }),
        };
        Require(receiver.Receive(Bytes(Contracts.ToJson(staleAuthority))) == "ignored" && receiver.Snapshot.Phase == "running",
            "Same-epoch resync revived a retired attempt");

        var bounded = new SessionReceiver(registry, initialJson, dedupLimit: 1);
        bounded.Receive(Bytes(steps[0]));
        bounded.Install(Bytes(Contracts.ToJson(bounded.Snapshot)));
        var newAuthority = staleAuthority with { AttemptId = "00000000-0000-0000-0000-000000000090" };
        ExpectError("CursorExpired", () => bounded.Receive(Bytes(Contracts.ToJson(newAuthority))));
        var newest = bounded.Snapshot with
        {
            Cursor = newAuthority.GetCursor(),
            Revision = newAuthority.Payload.Integer("revision"),
            Phase = newAuthority.Payload.Text("phase")!,
            AttemptId = newAuthority.AttemptId,
        };
        bounded.Install(Bytes(Contracts.ToJson(newest)));
        Require(bounded.ConnectionState == "connected" && bounded.Snapshot.AttemptId == newAuthority.AttemptId,
            "Authoritative snapshot could not recover a full retirement history");
        var evicted = staleAuthority with
        {
            EventId = steps[2].Text("eventId")!,
            Sequence = newest.Cursor.Sequence + 1,
            Payload = JsonSerializer.SerializeToElement(new { revision = newest.Revision + 1, phase = "closed" }),
        };
        ExpectError("CursorExpired", () => bounded.Receive(Bytes(Contracts.ToJson(evicted))));
        Require(bounded.Snapshot.AttemptId == newAuthority.AttemptId, "Evicted attempt altered projection");
    }

    internal static async Task CheckControlLimit(ContractRegistry registry)
    {
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var dispatcher = new ProtocolDispatcher(registry, output, diagnostics);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = JsonSerializer.SerializeToElement(1);
        var frame = "0"u8.ToArray();
        var calls = 0;
        var outstanding = Enumerable.Range(0, 32).Select(_ => dispatcher.DispatchAsync("EventCursor", frame, async _ =>
        {
            Interlocked.Increment(ref calls);
            await ready.Task;
            return reply;
        })).ToArray();
        Require(calls == 0 && (await Task.WhenAll(outstanding.Select(task => task.AsTask()))).All(result => !result),
            "Invalid controls took a slot");
        diagnostics.GetStringBuilder().Clear();

        var held = Enumerable.Range(0, 32).Select(_ => dispatcher.DispatchAsync("Sha256", Bytes(JsonSerializer.SerializeToElement(new string('a', 64))), async _ =>
        {
            Interlocked.Increment(ref calls);
            await ready.Task;
            return reply;
        }).AsTask()).ToArray();
        var validFrame = Bytes(JsonSerializer.SerializeToElement(new string('a', 64)));
        Require(calls == 32 && output.ToString().Length == 0, "32 requests were not simultaneously admitted");
        Require(!await dispatcher.DispatchAsync("Sha256", validFrame, _ => throw new InvalidOperationException("33rd request dispatched")),
            "33rd request accepted");
        Require(diagnostics.ToString().Trim() == "ResourceBusy", "Control saturation diagnostic differs");
        ready.SetResult();
        Require((await Task.WhenAll(held)).All(result => result), "Held request failed");
        Require(!await dispatcher.DispatchAsync("Sha256", validFrame, _ => throw new ContractError("PermissionDenied")), "Synthetic failure did not return");
        Require(await dispatcher.DispatchAsync("Sha256", validFrame, _ => ValueTask.FromResult(reply)), "Slot failed to return");
        Require(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).SequenceEqual(Enumerable.Repeat("1", 33)),
            "Diagnostics mixed into protocol output");
    }

    internal static void CheckFrameBoundaries(ContractRegistry registry)
    {
        var validValue = '"' + new string('a', 64) + '"';
        var exact = Encoding.UTF8.GetBytes(validValue.PadRight(1024 * 1024));
        registry.Decode("Sha256", exact);
        ExpectError("FrameTooLarge", () => registry.Decode("Sha256", Encoding.UTF8.GetBytes(validValue.PadRight(1024 * 1024 + 1))));
        var utf8Oversize = Encoding.UTF8.GetBytes("\"" + new string('中', 350_000) + "\"");
        ExpectError("FrameTooLarge", () => registry.Decode("Sha256", utf8Oversize));

        var nested = new string('[', 64) + "0" + new string(']', 64);
        Require(WireJson.Parse(Encoding.UTF8.GetBytes(nested)).ValueKind == JsonValueKind.Array, "64-deep value rejected");
        ExpectError("FrameTooDeep", () => WireJson.Parse(Encoding.UTF8.GetBytes("[" + nested + "]")));
        ExpectError("InvalidJson", () => WireJson.Parse("\uFEFF{}"u8));
        ExpectError("InvalidJson", () => WireJson.Parse("\"\\uDFFF\""u8));
    }

    internal static void CheckCanonicalNumbers()
    {
        // RFC 8785 Appendix B gives the binary64 patterns and their required decimal strings.
        (ulong Bits, string Expected)[] cases =
        [
            (0x8000000000000000, "0"),
            (0x0000000000000001, "5e-324"),
            (0x8000000000000001, "-5e-324"),
            (0x7fefffffffffffff, "1.7976931348623157e+308"),
            (0x4340000000000000, "9007199254740992"),
            (0x4430000000000000, "295147905179352830000"),
            (0x44b52d02c7e14af5, "9.999999999999997e+22"),
            (0x44b52d02c7e14af6, "1e+23"),
            (0x44b52d02c7e14af7, "1.0000000000000001e+23"),
            (0x444b1ae4d6e2ef4e, "999999999999999700000"),
            (0x444b1ae4d6e2ef4f, "999999999999999900000"),
            (0x444b1ae4d6e2ef50, "1e+21"),
            (0x3eb0c6f7a0b5ed8c, "9.999999999999997e-7"),
            (0x3eb0c6f7a0b5ed8d, "0.000001"),
            (0x41b3de4355555553, "333333333.3333332"),
            (0x41b3de4355555554, "333333333.33333325"),
            (0x41b3de4355555555, "333333333.3333333"),
            (0x41b3de4355555556, "333333333.3333334"),
            (0x41b3de4355555557, "333333333.33333343"),
            (0xbecbf647612f3696, "-0.0000033333333333333333"),
            (0x43143ff3c1cb0959, "1424953923781206.2"),
        ];
        foreach (var (bits, expected) in cases)
        {
            var source = JsonSerializer.SerializeToUtf8Bytes(BitConverter.UInt64BitsToDouble(bits));
            var actual = Encoding.UTF8.GetString(WireJson.Canonicalize(source));
            Require(actual == expected, $"Binary64 0x{bits:x16} expected {expected}, got {actual}");
        }
    }

    internal static void CheckSchemaDigests(ContractRegistry registry)
    {
        Require(registry.SchemaDigest("HookDefinition") == "85495f9bc5f0c7e510357c30866c6aa000bfeed748230d02481fbfb6485a81c8",
            "HookDefinition v1 schema digest changed.");
        Require(registry.SchemaDigest("HookInvocation") == "e91c72eeb82ca2ce9a8e2ded2caaf0d7eb98fa0b853bb47e2c55aac452b3c898",
            "HookInvocation v1 schema digest changed.");
        var commandEnvelopeDigest = registry.SchemaDigest("CommandEnvelope");
        Require(commandEnvelopeDigest == "2d089e70f6a8f7d5356df31d0f438a5c57a144bd42ca4d8927e1b9be7354f8ef",
            $"Command envelope manifest digest differs: {commandEnvelopeDigest}");
        // 2026-12-12: SessionStateRequest/SessionState/SessionSnapshotRequest joined the
        // session schema, so the transitive manifest moved. Recompute from the same files
        // rather than loosening the assertion.
        // 2026-12-13: SessionList and SessionPrompt contracts joined the session schema
        // with the F11 prompt/session-list slices; recomputed from the same files.
        var sessionSnapshotDigest = registry.SchemaDigest("SessionSnapshot");
        Require(sessionSnapshotDigest == "48d7a9a36eff4a7c8d410d869ed4d9baf1cf902e7cbd17cc7cc28b308d0419b9",
            $"Session snapshot manifest digest differs: {sessionSnapshotDigest}");
        var commandAvailabilityDigest = registry.SchemaDigest("CommandAvailabilityRequest");
        Require(commandAvailabilityDigest == "21d13bae24db52f789f479cad78fb3779cd51a68b900fa972ebfda4bcc921b47",
            $"Command availability request manifest digest differs: {commandAvailabilityDigest}");
    }

    private static void RunWithExpectedError(JsonElement data, Action run)
    {
        if (data.Text("error") is string error)
            ExpectError(error, run);
        else
            run();
    }

    private static void ExpectError(string code, Action run)
    {
        try
        {
            run();
        }
        catch (ContractError error)
        {
            Require(error.Code == code, $"Expected {code}, got {error.Code}");
            return;
        }
        throw new InvalidOperationException($"Expected {code}, call completed");
    }

    private static byte[] Bytes(JsonElement value) => Encoding.UTF8.GetBytes(value.GetRawText());

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
