using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Host.Authority;
using AgentLauncher.Host.Processes;
using AgentLauncher.Host.Protocol;
using AgentLauncher.Windows;

namespace AgentLauncher.Host.Tests;

internal static class LegacyAdmissionChecks
{
    internal static void Run(string scratch, string schemas, string worker, string node, string scenario,
        Dictionary<string, object?> evidence) => RunAsync(scratch, schemas, worker, node, scenario, evidence).GetAwaiter().GetResult();

    private static async Task RunAsync(string scratch, string schemas, string worker, string node, string scenario,
        Dictionary<string, object?> evidence)
    {
        var directory = Directory.CreateDirectory(Path.Combine(scratch, "legacy-admission-" + scenario + "-" + Guid.NewGuid().ToString("N"))).FullName;
        var coordinator = Directory.CreateDirectory(Path.Combine(directory, "coordinator")).FullName;
        var dataRoot = Directory.CreateDirectory(Path.Combine(directory, "data")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(directory, "project")).FullName;
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        var workingDirectory = Directory.CreateDirectory(Path.Combine(project, "subdirectory")).FullName;
        var counter = Path.Combine(project, "counter.txt");
        var descendant = Path.Combine(project, "descendant.txt");
        var script = Path.Combine(project, "fixture.cjs");
        File.WriteAllText(script, "const fs=require('node:fs'),cp=require('node:child_process');" +
            "fs.appendFileSync(process.argv[2],'once\\n');" +
            "const child=cp.spawn(process.execPath,['-e','setInterval(()=>{},1000)'],{stdio:'ignore'});" +
            "fs.writeFileSync(process.argv[3],String(child.pid));setInterval(()=>{},1000);");
        var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, "F06 actual legacy admission", workingDirectory,
            PhysicalDirectory.Workspace(workingDirectory), false, new(node, [script, counter, descendant], "exe"), 0,
            PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode);
        var digest = LaunchPlanDigest.Compute(plan);
        var registry = ContractRegistry.Load(schemas);
        using var authority = HostAuthority.Open(coordinator, registry, "0.1.0-alpha.1");
        var dropResume = scenario == "reply-loss";
        var dropped = 0;
        var launch = new LegacyBridgeLaunch(worker, Hash(worker), plan, Hash(node), new Dictionary<string, string>())
        {
            DropHostReply = (request, _) => Task.FromResult(dropResume && request.Name == "legacy.resume" && Interlocked.Increment(ref dropped) == 1)
        };
        using var session = await LegacyMonitorSession.StartFreshAsync(authority, dataRoot, launch);
        evidence["scope"] = "actual same-SID isolated Monitor and Node; no public startup or hardware";
        evidence["monitor"] = session.Monitor;
        evidence["attempt"] = session.Attempt;
        var machineFile = Path.Combine(coordinator, ".chipdeck-authority.json");
        var ledgerFile = Path.Combine(dataRoot, "control.json");

        if (scenario == "ledger-failure")
        {
            var original = File.ReadAllBytes(ledgerFile);
            using (File.Open(ledgerFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var failed = await Send(new("reserve", Guid.NewGuid(), Items: [plan]));
                Require(!failed.Ok, "Legacy publication failure reported success.");
                Require(File.ReadAllBytes(ledgerFile).AsSpan().SequenceEqual(original), "Failed publication changed the old ledger.");
                var held = authority.QueryLegacyAttempt(session.Binding, session.BridgeId, session.Attempt);
                Require(held.DurablePhase == "held" && held.Resources.Length == 2 && held.Process is null,
                    "Legacy publication failure lost the original Host hold.");
                evidence["heldAfterLegacyWriteFailure"] = held;
                Require(!File.Exists(counter), "Legacy publication failure executed the Agent.");
            }
        }

        var reserved = await Send(new("reserve", Guid.NewGuid(), Items: [plan]));
        Require(reserved.Ok && reserved.HostAttempt is { DurablePhase: "held", Process: null }, "Actual Monitor did not reserve through Host.");
        var firstHold = reserved.HostAttempt!;
        var replay = await Send(new("reserve", Guid.NewGuid(), Items: [plan]));
        Require(replay.Ok && SameResources(firstHold, replay.HostAttempt), "Original reserve replay changed claims or fencing tokens.");
        var other = authority.ClaimRoot(Directory.CreateDirectory(Path.Combine(directory, "other-root")).FullName).Binding;
        ExpectCode(() => authority.HoldResources(other, Guid.NewGuid().ToString("D"), true, project), "ResourceBusy");

        if (scenario == "lifecycle")
        {
            for (var i = 0; i < 15; i++) authority.HoldResources(other, Guid.NewGuid().ToString("D"), true, null);
            ExpectCode(() => authority.HoldResources(other, Guid.NewGuid().ToString("D"), true, null), "ResourceBusy");
            evidence["sharedAgentSlots"] = 16;
            var before = File.ReadAllBytes(machineFile);
            var wrong = await Send(Control("begin") with { Digest = new string('A', 64) });
            Require(!wrong.Ok && File.ReadAllBytes(machineFile).AsSpan().SequenceEqual(before), "Wrong plan digest changed Host occupancy.");
            var wrongEpoch = await Send(Control("begin") with { Epoch = Guid.NewGuid().ToString("N") });
            Require(!wrongEpoch.Ok && File.ReadAllBytes(machineFile).AsSpan().SequenceEqual(before), "Stale Monitor epoch changed Host occupancy.");
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            using (var intruder = new NamedPipeClientStream(".", session.Admission.Endpoint, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await intruder.ConnectAsync(timeout.Token);
                try { Require(await intruder.ReadAsync(new byte[1], timeout.Token) == 0, "Wrong OS peer received admission bytes."); }
                catch (IOException) { }
            }
        }

        var created = await Send(Control("begin"));
        Require(created.Ok && created.HostAttempt is { DurablePhase: "registered", ResumeState: "not-submitted", Process: not null },
            "Actual Monitor did not create a suspended Host process.");
        var process = created.HostAttempt!.Process!;
        using var parent = Process.GetProcessById(process.Pid);
        _ = parent.Handle;
        Require(!File.Exists(counter), "Agent ran before Host resume.");
        var scope = ApplicationDataDirectory.IpcScope(session.Monitor.UserSid, dataRoot);
        using var rootJob = new Job(@"Local\AgentLauncher-" + scope + "-cpu", openOnly: true);
        using var itemJob = new Job(@"Local\AgentLauncher-" + scope + "-" + plan.Id.ToString("N"), openOnly: true);
        Require(rootJob.Members().Contains(process.Pid) && itemJob.Members().Contains(process.Pid), "Host lost original legacy Job ancestry.");

        if (scenario == "drain")
        {
            authority.BeginRootDrain(session.Binding);
            Require(!(await Send(Control("resume"))).Ok && !File.Exists(counter), "Root fence allowed a new legacy resume.");
            var stoppedBeforeResume = await Send(Control("stop-local"));
            Require(stoppedBeforeResume.Ok && stoppedBeforeResume.HostAttempt is { DurablePhase: "stopped", JobEmpty: true },
                "Root fence blocked independent stop control.");
            Require(parent.WaitForExit(2000) && itemJob.Members().Length == 0, "Suspended Agent was not drained.");
            evidence["stoppedBeforeResume"] = stoppedBeforeResume.HostAttempt;
            return;
        }

        var resumed = await Send(Control("resume"));
        Require(dropResume ? !resumed.Ok : resumed.Ok, "Resume response did not reflect the injected reply loss.");
        await Until(() => File.Exists(counter) && File.Exists(descendant));
        // writeFileSync publishes the name before the writer closes the handle.
        string publishedPid;
        var readable = Stopwatch.StartNew();
        while (true)
        {
            try { publishedPid = File.ReadAllText(descendant); break; }
            catch (IOException) when (readable.Elapsed < TimeSpan.FromSeconds(2)) { await Task.Delay(20); }
        }
        using var child = Process.GetProcessById(int.Parse(publishedPid));
        _ = child.Handle;
        var queried = await Send(Control("attempt"));
        Require(queried.Ok && queried.HostAttempt is { DurablePhase: "running", ResumeState: "resumed" } &&
            queried.HostAttempt.ProcessClaimId == created.HostAttempt.ProcessClaimId, "Original query lost the committed running attempt.");
        Require(!(await Send(Control("resume"))).Ok, "Repeated resume was admitted again.");
        Require(File.ReadAllLines(counter).Length == 1, "Original Agent effect was duplicated.");
        evidence["effectCount"] = 1;
        evidence["replyLossInjected"] = dropped;
        if (scenario is "stop-failure" or "legacy-stop-failure")
        {
            var blockedFile = scenario == "stop-failure" ? machineFile : ledgerFile;
            var before = File.ReadAllBytes(blockedFile);
            using (File.Open(blockedFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Require(!(await Send(Control("stop-local"))).Ok, "Failed stop record publication reported durable success.");
                Require(parent.WaitForExit(2000) && child.WaitForExit(2000) && itemJob.Members().Length == 0,
                    "Stop record failure prevented targeted process-tree drain.");
                Require(File.ReadAllBytes(blockedFile).AsSpan().SequenceEqual(before), "Failed stop publication changed the blocked record.");
                evidence["drainedWithoutDurableRelease"] = true;
                evidence["blockedRecord"] = Path.GetFileName(blockedFile);
                if (scenario == "legacy-stop-failure")
                {
                    Require(!(await Send(Control("attempt"))).Ok,
                        "Locked legacy ledger reported a published terminal projection.");
                    Require(File.ReadAllBytes(ledgerFile).AsSpan().SequenceEqual(before),
                        "Query overwrote the blocked legacy ledger.");
                }
            }
            if (scenario == "legacy-stop-failure")
            {
                var recovered = await Send(Control("attempt"));
                Require(recovered.Ok && recovered.HostAttempt is { DurablePhase: "stopped", JobEmpty: true } &&
                    recovered.Entries is [{ State: "Settled" }], "Original query did not publish the recovered stop projection.");
                Require(File.ReadAllLines(counter).Length == 1, "Stop recovery replayed Agent execution.");
                evidence["recoveredStop"] = recovered.HostAttempt;
            }
            return;
        }
        var stopped = await Send(Control("stop-local"));
        Require(stopped.Ok && stopped.HostAttempt is { DurablePhase: "stopped", ResumeState: "stopped", ParentExited: true, JobEmpty: true },
            "Actual Monitor did not receive a durable Host stop.");
        Require(parent.WaitForExit(2000) && child.WaitForExit(2000) && itemJob.Members().Length == 0,
            "Original legacy Agent Job retained descendants after stop.");
        NativeIdentity.Verify(session.Monitor);
        var reacquired = authority.HoldResources(other, Guid.NewGuid().ToString("D"), true, project);
        Require(reacquired.All(claim => claim.FencingToken > firstHold.Resources.Max(resource => resource.FencingToken)),
            "Stopped project was not reacquired with newer fencing tokens.");
        evidence["stopped"] = stopped.HostAttempt;
        evidence["reacquired"] = reacquired;

        var beforeFallback = File.ReadAllBytes(ledgerFile);
        foreach (var argv in new[] { new[] { "monitor" }, new[] { "run", plan.Id.ToString("D") }, new[] { "pane", plan.Id.ToString("D") } })
        {
            var start = new ProcessStartInfo(worker) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = dataRoot };
            foreach (var arg in argv) start.ArgumentList.Add(arg);
            start.Environment["AGENT_LAUNCHER_TEST_ROOT"] = dataRoot;
            using var rejected = Process.Start(start) ?? throw new IOException("Could not start fallback refusal fixture.");
            var output = rejected.StandardOutput.ReadToEndAsync(); var error = rejected.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await rejected.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(output, error);
            Require(rejected.ExitCode != 0, "Ordinary Worker bypassed enrolled-root admission.");
        }
        Require(File.ReadAllBytes(ledgerFile).AsSpan().SequenceEqual(beforeFallback) && File.ReadAllLines(counter).Length == 1,
            "Refused ordinary fallback changed the old ledger or executed an effect.");

        Request Control(string operation) => new(operation, Guid.NewGuid(), Attempt: plan.Id, Epoch: session.MonitorEpoch, Digest: digest);
        async Task<Response> Send(Request request)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var pipe = new NamedPipeClientStream(".", "AgentLauncher-" + ApplicationDataDirectory.IpcScope(session.Monitor.UserSid, dataRoot),
                PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token);
            Require(NativeIdentity.PipePeer(pipe, false) == session.Monitor, "Legacy client connected to the wrong actual Monitor.");
            await LegacyAdmissionWire.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(request), timeout.Token);
            return JsonSerializer.Deserialize<Response>(await LegacyAdmissionWire.ReadAsync(pipe, timeout.Token)) ?? throw new IOException("Missing Monitor response.");
        }
    }

    private static bool SameResources(LegacyAttemptSnapshot expected, LegacyAttemptSnapshot? actual) => actual is not null &&
        expected.Attempt == actual.Attempt && expected.Resources.SequenceEqual(actual.Resources);
    private static string Hash(string path) { using var file = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(file)); }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void ExpectCode(Action action, string code)
    {
        try { action(); } catch (ContractError error) when (error.Code == code) { return; }
        throw new InvalidOperationException("Expected " + code);
    }
    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }
}
