#if INTEGRATION_TESTS
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool WaitNamedPipe(string name, uint milliseconds);

    private async Task<string> RunFourPaneDrainAsync(string report)
    {
        var node = Commands.FindExe("node.exe") ?? throw new IOException("Node fixture missing.");
        var project = Directory.CreateDirectory(Path.Combine(Store.Root, "project")).FullName;
        var script = Store.FilePath("drain.cjs");
        File.WriteAllText(script, """
            const fs = require('node:fs');
            const path = require('node:path');
            const burst = ('X'.repeat(127) + '\n').repeat(256);
            const gate = setInterval(() => {
                if (!fs.existsSync(path.join(__dirname, 'release'))) return;
                clearInterval(gate);
                let batches = 0;
                function write() {
                    process.stdout.write(burst + 'batch-' + (++batches) + '\n', () => {
                        if (batches < 64) return setTimeout(write, 30);
                        const tail = 'HISTORY-' + process.pid + '\n' + 'tail\n'.repeat(80) + 'DONE-' + process.pid + '\n';
                        process.stdout.write(tail, () => fs.writeFileSync('drained', 'done'));
                    });
                }
                write();
            }, 25);
            console.log('READY-' + process.pid);
            process.stdin.setEncoding('utf8');
            process.stdin.on('data', text => { if (text.includes('quit')) process.exit(0); });
            setTimeout(() => process.exit(9), 120000);
            """);
        config = new Configuration { EmbeddedTerminal = true, Draft = new() { Project = project, DirectoryMode = "shared",
            Slots = Enumerable.Range(1, 4).Select(index => new Slot { Enabled = true, AgentId = "chipdeck",
                Directory = Directory.CreateDirectory(Path.Combine(project, "pane-" + index)).FullName,
                Profiles = new() { ["chipdeck"] = new() { Executable = node, Arguments = [script] } } }).ToList() } };
        Store.Save(configPath, config);
        Render();
        var slots = config.Draft.Slots.Select(slot => slot.Id).ToHashSet();
        ControlEntry[] FixtureEntries() => Store.Read<Ledger>(Store.FilePath("control.json"))?.Entries
            .Where(e => e.Plan.SourceSlotId is Guid slot && slots.Contains(slot)).ToArray() ?? [];
        try
        {
            await LaunchAsync();
            var plans = FixtureEntries().Select(entry => entry.Plan).OrderBy(p => p.Position).ToArray();
            if (plans.Length != 4 || embeddedViews.Count != 4) throw new IOException("四窗格启动失败 " + ErrorText.Text);
            await WaitUntil(() => plans.All(p => embeddedViews[p.Id].Card.ViewportText.Contains("READY-")), "四个首屏");
            var agents = plans.Select(p => Store.Read<Receipt>(Store.ReceiptPath(p.Id))!).ToArray();
            var hosts = plans.Select(p => Store.Read<EmbeddedMarker>(Marker(p.Id))!).ToArray();
            if (agents.Any(a => a.Phase != "Started") || agents.Select(a => a.Pid).Distinct().Count() != 4 ||
                hosts.Select(h => h.Pid).Distinct().Count() != 4) throw new IOException("四个独立进程未就绪。");
            foreach (var p in plans) embeddedViews[p.Id].Client!.Dispose();
            await WaitUntil(() => plans.All(p => embeddedViews[p.Id].Finished), "四个视图断开");
            // The probe sends no resize or input. Either would conceal a missing first snapshot on a quiet connection.
            var before = await Task.WhenAll(plans.Select(p => FirstFrame(p.Id)));
            // Wait for each single-instance pipe to be listening again before releasing the writers.
            await WaitUntil(() => plans.All(p => WaitNamedPipe(@"\\.\pipe\" + TerminalPipeClient.PipeName(p.Id), 1)), "宿主确认分离");
            var memory = new List<(long Ms, long Private, long WorkingSet)>();
            var clock = Stopwatch.StartNew();
            void Sample()
            {
                long bytes = 0, resident = 0;
                foreach (var host in hosts)
                {
                    using var process = Process.GetProcessById(host.Pid);
                    if (process.StartTime.ToUniversalTime().ToFileTimeUtc() != host.ProcessTime) throw new IOException("宿主身份改变。");
                    bytes += process.PrivateMemorySize64;
                    resident += process.WorkingSet64;
                }
                memory.Add((clock.ElapsedMilliseconds, bytes, resident));
            }
            Sample();
            File.WriteAllText(Store.FilePath("release"), "");
            var completedMs = new long?[plans.Length];
            await WaitUntil(() =>
            {
                Sample();
                for (var i = 0; i < plans.Length; i++)
                    if (completedMs[i] is null && File.Exists(Path.Combine(plans[i].Cwd, "drained"))) completedMs[i] = clock.ElapsedMilliseconds;
                return completedMs.All(ms => ms.HasValue);
            }, "四个离线输出标记");
            await Task.Delay(500); // Let ConPTY deliver the last write, then reconnect with the fixtures silent.
            Sample();
            var first = await Task.WhenAll(plans.Select(p => FirstFrame(p.Id)));
            var deltas = first.Select((f, i) => f.Generation - before[i].Generation).ToArray();
            var current = first.Select((f, i) => TerminalText.Selection(f.Visible, f.Columns, 0, f.Visible.Length).Contains("DONE-" + agents[i].Pid)).ToArray();
            foreach (var p in plans) OpenEmbedded(p);
            await WaitUntil(() => plans.Select((p, i) => embeddedViews[p.Id].Card.ViewportText.Contains("DONE-" + agents[i].Pid)).All(v => v), "重连后的四个工作台画面");
            for (var i = 0; i < plans.Length; i++)
            {
                var p = plans[i];
                var active = Store.Read<Receipt>(Store.ReceiptPath(p.Id));
                using var agent = Process.GetProcessById(agents[i].Pid);
                if (active is not { Phase: "Started" } || active.Pid != agent.Id || active.ProcessTime != agents[i].ProcessTime ||
                    agent.HasExited || agent.StartTime.ToUniversalTime().ToFileTimeUtc() != active.ProcessTime ||
                    Store.Read<EmbeddedMarker>(Marker(p.Id)) != hosts[i]) throw new IOException("重连更换了进程 " + p.Id);
                var transcript = await ReadPaneTranscriptAsync(embeddedViews[p.Id]);
                if (!transcript.Split(Environment.NewLine).Contains("HISTORY-" + agent.Id)) throw new IOException("离线历史缺失 " + p.Id);
            }
            await Task.WhenAll(plans.Select(p => embeddedViews[p.Id].Client!.SendInputAsync("quit\r"u8.ToArray(), default)));
            await WaitUntil(() => plans.Select((p, i) => Store.Read<Receipt>(Store.ReceiptPath(p.Id)) is { Phase: "Finished", ExitCode: 0 } end
                && end.Pid == agents[i].Pid && end.ProcessTime == agents[i].ProcessTime && embeddedViews[p.Id].Card.Applied?.ExitCode == 0).All(v => v), "带原进程身份的四份退出回执及终帧");
            foreach (var p in plans) RemoveEmbedded(p.Id);
            await WaitUntil(() => plans.All(p => !EmbeddedHostAlive(Marker(p.Id))), "四个宿主退出");
            var passed = current.All(v => v) && deltas.All(delta => delta == 1);
            Store.Save(report, new { Stage = "drain-four", Passed = passed, PayloadBytesPerPane = 64 * 32768,
                Panes = plans.Select((p, i) => new { Attempt = p.Id, Agent = agents[i].Pid, agents[i].ProcessTime, Host = hosts[i],
                    WriteMs = completedMs[i], Frames = deltas[i], FreshFirstFrame = current[i], Receipt = "Finished", ExitCode = 0 }),
                HostMemory = memory.Select(s => new { s.Ms, PrivateBytes = s.Private, WorkingSetBytes = s.WorkingSet }) });
            if (!passed) throw new IOException("重新连接首帧或离线帧数异常，详见 " + report);
            return "exit";
        }
        catch
        {
            foreach (var entry in FixtureEntries().Where(e => !Store.IsTerminal(e))) await ManagedTaskStop.StopAsync(entry.Plan.Id);
            throw;
        }

        static string Marker(Guid id) => Store.FilePath(Path.Combine("attempts", id.ToString("N"), "embedded.json"));
        static async Task WaitUntil(Func<bool> ready, string description)
        {
            var deadline = Stopwatch.StartNew();
            while (!ready())
            {
                if (deadline.Elapsed >= TimeSpan.FromSeconds(30)) throw new IOException("等待超时 " + description);
                await Task.Delay(100);
            }
        }
        static async Task<TerminalSnapshot> FirstFrame(Guid id)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var pipe = new NamedPipeClientStream(".", TerminalPipeClient.PipeName(id), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token);
            var bytes = await TerminalWire.ReadFrameAsync(pipe, timeout.Token);
            return bytes != null && TerminalWire.Decode(bytes)?.Snapshot is { IsWellFormed: true } frame ? frame : throw new IOException("未收到完整首帧 " + id);
        }
    }
}
#endif
