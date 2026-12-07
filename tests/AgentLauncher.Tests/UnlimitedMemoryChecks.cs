using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class UnlimitedMemoryChecks
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocation, uint protection);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFree(IntPtr address, UIntPtr size, uint type);

    // Commit pages without touching them: this crosses the old Job limit without filling physical RAM.
    // The finite lifetime also releases the allocation if the test driver exits unexpectedly.
    public static int HoldCommitted(string output, int mebibytes, string[] arguments)
    {
        TestIsolation.Require();
        if (mebibytes is < 1 or > 2180) throw new ArgumentOutOfRangeException(nameof(mebibytes));
        var address = VirtualAlloc(IntPtr.Zero, (UIntPtr)((ulong)mebibytes * ResourcePolicy.MiB), 0x3000, 4);
        if (address == IntPtr.Zero) return 37;
        try
        {
            Store.Save(output, new FixtureEvidence(Environment.ProcessId, (ulong)mebibytes * ResourcePolicy.MiB,
                Environment.GetEnvironmentVariable(OmpMemoryGuard.PipeEnvironment), arguments));
            var deadline = Stopwatch.StartNew();
            while (!File.Exists(output + ".release") && deadline.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(20);
            return 0;
        }
        finally { VirtualFree(address, UIntPtr.Zero, 0x8000); }
    }

    public static async Task<int> RunAsync()
    {
        TestIsolation.Require();
        if (Environment.GetEnvironmentVariable("AGENT_LAUNCHER_FAKE_SAMPLE") != "1")
            throw new IOException("Unlimited memory checks require AGENT_LAUNCHER_FAKE_SAMPLE=1.");
        Directory.CreateDirectory(Store.Root);
        Assert(!File.Exists(Store.FilePath("control.json")), "Unlimited memory checks require a fresh isolated root.");
        var cwd = Store.FilePath("unlimited-cwd");
        Directory.CreateDirectory(cwd);
        var previousLow = Environment.GetEnvironmentVariable("AGENT_LAUNCHER_FAKE_MEMORY_LOW");
        var previousPipe = Environment.GetEnvironmentVariable(OmpMemoryGuard.PipeEnvironment);
        var previousSampleFailure = Environment.GetEnvironmentVariable("AGENT_LAUNCHER_FAIL_MEMORY_SAMPLE");
        Environment.SetEnvironmentVariable("AGENT_LAUNCHER_FAKE_MEMORY_LOW", "1");
        Environment.SetEnvironmentVariable(OmpMemoryGuard.PipeEnvironment, null);
        var workers = new List<Process>();
        var plans = new List<LaunchItem>();
        var results = new List<object>();
        var failures = 0;
        Process? monitor = null;

        void SaveAuthority(string mode = ResourcePolicy.UnlimitedMode, int cpuRate = 2500)
        {
            var config = new Configuration();
            config.Draft.Project = cwd;
            config.Draft.DirectoryMode = "shared";
            config.Draft.Resource.Mode = mode;
            config.Draft.Resource.CpuRate = cpuRate;
            Store.Save(Store.FilePath("configuration.json"), config);
        }

        async Task Test(string name, Func<Task> body)
        {
            try { await body(); Console.WriteLine("PASS " + name); results.Add(new { name, passed = true }); }
            catch (Exception error) { failures++; Console.WriteLine("FAIL " + name + ": " + error); results.Add(new { name, passed = false, error = error.ToString() }); }
        }

        LaunchItem Item(string name, int mebibytes, string mode = ResourcePolicy.UnlimitedMode)
        {
            var id = Guid.NewGuid();
            var arguments = new[] { "--unlimited-memory-fixture", Store.FilePath(id.ToString("N") + ".json"), mebibytes.ToString(System.Globalization.CultureInfo.InvariantCulture), "--config", "task.maxConcurrency=7", "中文 & spaces" };
            var command = Commands.Resolve("chipdeck", new() { Executable = Environment.ProcessPath!, Arguments = arguments });
            var item = new LaunchItem(id, Guid.NewGuid(), 1, name, cwd, PhysicalDirectory.Workspace(cwd), true, command,
                mode == ResourcePolicy.UnlimitedMode ? 0 : ResourcePolicy.DefaultJobMemoryLimit,
                PlanningBytes: mode == ResourcePolicy.UnlimitedMode ? 0 : ResourcePolicy.DefaultPlanningBytes,
                ResourceMode: mode, AgentId: "chipdeck");
            plans.Add(item);
            return item;
        }

        async Task Reserve(LaunchItem item)
        {
            var reply = await Ipc.SendAsync(new("reserve", Guid.NewGuid(), [item]));
            Assert(reply.Ok, reply.Message);
        }

        async Task<Receipt> Start(LaunchItem item)
        {
            var start = new ProcessStartInfo(Store.WorkerPath)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("run"); start.ArgumentList.Add(item.Id.ToString());
            var worker = Process.Start(start)!;
            workers.Add(worker); worker.StandardInput.Close();
            _ = worker.StandardOutput.ReadToEndAsync(); _ = worker.StandardError.ReadToEndAsync();
            var timer = Stopwatch.StartNew();
            var output = item.Command.Arguments[1];
            while (Store.Read<Receipt>(Store.ReceiptPath(item.Id)) is not { Phase: "Started" } || !File.Exists(output))
            {
                Assert(!worker.HasExited, "fixture exited before readiness: " + JsonSerializer.Serialize(Store.Read<Receipt>(Store.ReceiptPath(item.Id)), Store.Json));
                Assert(timer.Elapsed < TimeSpan.FromSeconds(12), "fixture did not start within 12 seconds");
                await Task.Delay(40);
            }
            return Store.Read<Receipt>(Store.ReceiptPath(item.Id))!;
        }

        async Task<ControlEntry> Entry(LaunchItem item)
        {
            var reply = await Ipc.SendAsync(new("attempt", Guid.NewGuid(), Attempt: item.Id, Digest: Store.Digest(item)));
            Assert(reply.Ok && reply.Entries is { Length: 1 }, reply.Message);
            return reply.Entries![0];
        }

        try
        {
            await Test("R43 Omp resolution preserves user arguments without memory guard or tool concurrency injection", () =>
            {
                string[] arguments = ["--config", "task.maxConcurrency=7", "--resume", "session path", "--", "literal --extension"];
                var command = Commands.Resolve("chipdeck", new() { Executable = Environment.ProcessPath!, Arguments = arguments });
                Assert(command.Arguments.SequenceEqual(arguments), "Omp command changed user arguments or inserted options");
                Assert(!OmpMemoryGuard.IsAttached(command), "Omp command still auto-loads the guard that overrides tool concurrency");
                return Task.CompletedTask;
            });

            await Test("R43 preparing a migrated shared-pool draft yields an unlimited plan without a memory pool", async () =>
            {
                var old = new Configuration { SchemaVersion = 2 };
                old.Draft.SchemaVersion = 2;
                old.Draft.Project = cwd;
                old.Draft.DirectoryMode = "shared";
                old.Draft.Resource = new()
                {
                    Mode = "custom", JobMemoryLimit = 2 * ResourcePolicy.GiB, PlanningBytes = ResourcePolicy.DefaultPlanningBytes,
                    Pool = ResourcePolicy.PoolShared, PoolMemoryLimit = 4 * ResourcePolicy.GiB, CpuRate = 2500
                };
                old.Draft.Slots = [new()
                {
                    Enabled = true, AgentId = "chipdeck", Directory = cwd,
                    Profiles = new() { ["chipdeck"] = new() { Executable = Environment.ProcessPath!, Arguments = ["--hold", "1"] } }
                }];
                var migrated = ConfigurationCompatibility.Accept(old);
                Assert(migrated.Draft.Resource is { Mode: ResourcePolicy.UnlimitedMode, Pool: ResourcePolicy.PoolShared, CpuRate: 2500 },
                    "migration discarded retained settings or CPU preference");
                var prepared = await new WorkspacePreparer().PrepareAsync(migrated.Draft, _ => { }, _ => Task.FromResult(false), CancellationToken.None);
                Assert(prepared is [{ Budget: 0, PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode, PoolId: null, Shared: true }],
                    "preparation revived a retained cap, planning estimate or shared memory pool");
                Assert(prepared[0].SourceSlotId == migrated.Draft.Slots[0].Id && prepared[0].Command.Arguments.SequenceEqual(new[] { "--hold", "1" })
                    && !OmpMemoryGuard.IsAttached(prepared[0].Command), "prepared plan changed source identity or Agent arguments");
                Assert(!File.Exists(Store.ReceiptPath(prepared[0].Id)) && !File.Exists(Store.FilePath("control.json")),
                    "preparing a shared directory launched or reserved an Agent");
            });

            SaveAuthority();
            var initial = await Ipc.EnsureMonitorAsync();
            Assert(initial.Ok, initial.Message);
            monitor = Process.GetProcessById(Store.Read<int>(Store.FilePath("monitor-pid.json")));
            _ = monitor.Handle;
            Assert(string.Equals(monitor.MainModule?.FileName, Store.WorkerPath, StringComparison.OrdinalIgnoreCase)
                && Store.Read<Ledger>(Store.FilePath("control.json"))?.BootId == Store.BootId(), "isolated monitor identity mismatch");

            await Test("R43 zero-memory readings admit an unlimited Job above 2 GiB while CPU and exact managed stop remain active", async () =>
            {
                var sample = await Ipc.SendAsync(new("status", Guid.NewGuid()));
                Assert(sample.Memory is { Available: 0, CommitAvailable: 0, CpuPercent: 5 }, "low-memory fixture did not reach the monitor");
                var item = Item("unlimited-above-old-cap", 2180);
                try
                {
                    await Reserve(item);
                    var receipt = await Start(item);
                    using var child = Process.GetProcessById(receipt.Pid);
                    _ = child.Handle;
                    Assert(child.StartTime.ToFileTimeUtc() == receipt.ProcessTime, "receipt does not bind exact child identity");
                    using var job = new Job(Store.JobName(item.Id), openOnly: true);
                    using var root = new Job(Store.RootJob, openOnly: true);
                    var limits = ReadLimits(job);
                    Assert(limits.JobMemory == UIntPtr.Zero && (limits.Basic.Flags & (0x100u | 0x200u)) == 0, "kernel still enforces process or Job memory limit");
                    Assert(job.QueryMemory() is { LimitBytes: 0, PeakBytes: > 2 * ResourcePolicy.GiB }, "kernel evidence did not cross the old 2 GiB cap");
                    Assert(job.QueryCurrentCommit() is > 2 * ResourcePolicy.GiB, "live fixture did not hold the committed allocation");
                    Assert(job.Members().Contains(receipt.Pid) && root.Members().Contains(receipt.Pid), "unlimited child escaped managed Jobs");
                    Assert(root.QueryCpuRate() is { Flags: 5, Rate: 2500 }, "root CPU hard cap did not preserve the configured 25 percent rate");
                    var entry = await Entry(item);
                    Assert(entry.Plan is { Budget: 0, PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode, PoolId: null }
                        && entry is { Mode: ResourcePolicy.UnlimitedMode, JobMemoryLimit: 0, PlanningBytes: 0, PhysicalFloor: 0, CommitFloor: 0, Pool: ResourcePolicy.PoolIndependent }, "unlimited metadata retained a memory restriction");
                    Assert(Store.Read<Ledger>(Store.FilePath("control.json"))!.Pools.Count == 0, "unlimited launch created a memory pool");
                    var fixture = Store.Read<FixtureEvidence>(item.Command.Arguments[1])!;
                    Assert(fixture.Pid == receipt.Pid && fixture.Bytes == 2180 * ResourcePolicy.MiB
                        && fixture.GuardPipe is null && fixture.Arguments.SequenceEqual(item.Command.Arguments), "runtime changed Omp arguments or injected a memory guard environment");
                    var rejected = await Ipc.SendAsync(new("stop", Guid.NewGuid(), Attempt: item.Id, Digest: new string('0', 64)));
                    Assert(!rejected.Ok && !child.HasExited, "wrong plan identity stopped the unlimited task");
                    await ManagedTaskStop.StopAsync(item.Id);
                    Assert(child.WaitForExit(3000) && job.Members().Length == 0 && Store.IsTerminal(await Entry(item)), "managed stop did not drain the unlimited task");
                }
                finally { await StopIfPresent(item); }
            });

            await Test("R44 CPU cap changes live and unlimited Git crosses its old limit", async () =>
            {
                SaveAuthority(cpuRate:0);
                var item=Item("unlimited-git-above-old-cap",1152) with{Kind="git",AgentId=null};
                plans.Add(item);
                try
                {
                    Assert((await Ipc.SendAsync(new("status",Guid.NewGuid()))).RootCpuRate==0,"monitor did not disable CPU control");
                    await Reserve(item);var receipt=await Start(item);
                    using var child=Process.GetProcessById(receipt.Pid);_=child.Handle;
                    using var root=new Job(Store.RootJob,openOnly:true);
                    using var job=new Job(Store.JobName(item.Id),openOnly:true);
                    Assert(root.QueryCpuRate() is {Flags:0}&&job.QueryMemory() is {LimitBytes:0,PeakBytes:>ResourcePolicy.GiB},"Git or shared CPU still capped");
                    foreach(var rate in new[]{10000,2500,0})
                    {
                        SaveAuthority(cpuRate:rate);var status=await Ipc.SendAsync(new("status",Guid.NewGuid()));
                        Assert(status.Ok&&status.RootCpuRate==rate&&!child.HasExited&&child.StartTime.ToFileTimeUtc()==receipt.ProcessTime,"live CPU change interrupted task or was not applied");
                    }
                    File.WriteAllText(item.Command.Arguments[1]+".release","");
                    Assert(child.WaitForExit(3000),"unlimited Git did not finish normally");
                    for(var i=0;i<75&&!Store.IsTerminal(await Entry(item));i++)await Task.Delay(40);
                    Assert(job.Members().Length==0&&Store.IsTerminal(await Entry(item)),"finished Git still occupies its Job");
                }
                finally{File.WriteAllText(item.Command.Arguments[1]+".release","");SaveAuthority();}
            });

            await Test("R43 migrating editable settings leaves an active legacy Job cap and frozen metadata intact", async () =>
            {
                SaveAuthority("custom");
                var item = Item("legacy-capped", 64, "custom");
                try
                {
                    await Reserve(item);
                    var receipt = await Start(item);
                    using var child = Process.GetProcessById(receipt.Pid);
                    _ = child.Handle;
                    using var job = new Job(Store.JobName(item.Id), openOnly: true);
                    var before = await Entry(item);
                    var old = Store.Read<Configuration>(Store.FilePath("configuration.json"))!;
                    old.SchemaVersion = 2; old.Draft.SchemaVersion = 2;
                    var migrated = ConfigurationCompatibility.Accept(old);
                    Assert(migrated.Draft.Resource is { Mode: ResourcePolicy.UnlimitedMode, CpuRate: 2500 }, "old editable settings or CPU preference were not migrated");
                    Store.Save(Store.FilePath("configuration.json"), migrated);
                    var after = await Entry(item);
                    Assert(JsonSerializer.Serialize(after.Plan, Store.Json) == JsonSerializer.Serialize(before.Plan, Store.Json) && after.Digest == before.Digest
                        && after is { Mode: "custom", JobMemoryLimit: ResourcePolicy.DefaultJobMemoryLimit }
                        && after.Plan is { ResourceMode: "custom", Budget: ResourcePolicy.DefaultJobMemoryLimit }, "migration relabeled the running capped plan as unlimited");
                    Assert(!child.HasExited && child.StartTime.ToFileTimeUtc() == receipt.ProcessTime
                        && job.Members().Contains(receipt.Pid) && job.QueryMemory() is { LimitBytes: ResourcePolicy.DefaultJobMemoryLimit }
                        && (ReadLimits(job).Basic.Flags & 0x200u) != 0, "migration changed the live legacy Job cap or ownership");
                    using var root = new Job(Store.RootJob, openOnly: true);
                    Assert(root.QueryCpuRate() is { Flags: 5, Rate: 2500 }, "migration changed the live root CPU cap");
                    var next = Item("post-migration-unlimited", 64);
                    try
                    {
                        await Reserve(next);
                        Assert((await Entry(next)).Plan is { Budget: 0, ResourceMode: ResourcePolicy.UnlimitedMode, PoolId: null }, "migrated authority still capped new plans");
                    }
                    finally { await StopIfPresent(next); }
                    await ManagedTaskStop.StopAsync(item.Id);
                    Assert(child.WaitForExit(3000) && job.Members().Length == 0, "legacy Job could no longer be stopped after migration");
                }
                finally { await StopIfPresent(item); SaveAuthority(); }
            });

            await Test("ACC-U15 native sampling failure keeps monitor stop authority and unlimited launch available while capped launch stays blocked", async () =>
            {
                CleanupCustody();
                if (monitor is not null)
                {
                    if (!monitor.HasExited) { monitor.Kill(); await monitor.WaitForExitAsync(); }
                    monitor.Dispose(); monitor = null;
                }
                Environment.SetEnvironmentVariable("AGENT_LAUNCHER_FAIL_MEMORY_SAMPLE", "1");
                SaveAuthority();
                var restarted = await Ipc.EnsureMonitorAsync();
                Assert(restarted.Ok && restarted.Memory is null, "sampler failure prevented monitor startup or invented telemetry: " + restarted.Message);
                monitor = Process.GetProcessById(Store.Read<int>(Store.FilePath("monitor-pid.json")));
                _ = monitor.Handle;
                Assert(string.Equals(monitor.MainModule?.FileName, Store.WorkerPath, StringComparison.OrdinalIgnoreCase), "sampler-failure monitor identity mismatch");
                var item = Item("unlimited-without-native-sample", 64);
                try
                {
                    await Reserve(item);
                    var receipt = await Start(item);
                    using var child = Process.GetProcessById(receipt.Pid);
                    _ = child.Handle;
                    using var job = new Job(Store.JobName(item.Id), openOnly: true);
                    var observed = await Ipc.SendAsync(new("status", Guid.NewGuid()));
                    Assert(observed.Ok && observed.Memory is null && !monitor.HasExited && job.Members().Contains(receipt.Pid)
                        && child.StartTime.ToFileTimeUtc() == receipt.ProcessTime, "sampling failure broke live authority or fabricated readings");
                    await ManagedTaskStop.StopAsync(item.Id);
                    Assert(child.WaitForExit(3000) && job.Members().Length == 0 && Store.IsTerminal(await Entry(item)), "sampling failure prevented exact managed stop");
                }
                finally { await StopIfPresent(item); }
                SaveAuthority("custom");
                var capped = Item("capped-without-native-sample", 64, "custom");
                try
                {
                    var denied = await Ipc.SendAsync(new("reserve", Guid.NewGuid(), [capped]));
                    Assert(!denied.Ok && !monitor.HasExited && Store.Read<Ledger>(Store.FilePath("control.json"))!.Entries.All(entry => entry.Plan.Id != capped.Id)
                        && !File.Exists(Store.ReceiptPath(capped.Id)), "missing native samples admitted a capped plan or ended the monitor");
                }
                finally { SaveAuthority(); }
            });
        }
        finally
        {
            foreach (var item in plans)
            {
                try { using var job = new Job(Store.JobName(item.Id), openOnly: true); Native.Check(Native.TerminateJobObject(job.Handle, 1)); }
                catch (System.ComponentModel.Win32Exception) { }
            }
            foreach (var worker in workers)
            {
                try { if (!worker.HasExited && !worker.WaitForExit(3000)) { worker.Kill(); worker.WaitForExit(3000); } }
                catch (InvalidOperationException) { }
                worker.Dispose();
            }
            CleanupCustody();
            if (monitor is not null)
            {
                try { if (!monitor.HasExited) { monitor.Kill(); monitor.WaitForExit(3000); } }
                catch (InvalidOperationException) { }
                monitor.Dispose();
            }
            Environment.SetEnvironmentVariable("AGENT_LAUNCHER_FAKE_MEMORY_LOW", previousLow);
            Environment.SetEnvironmentVariable(OmpMemoryGuard.PipeEnvironment, previousPipe);
            Environment.SetEnvironmentVariable("AGENT_LAUNCHER_FAIL_MEMORY_SAMPLE", previousSampleFailure);
            Store.Save(Store.FilePath("unlimited-memory-results.json"), results);
        }
        Console.WriteLine($"RESULT {results.Count - failures} passed, {failures} failed. {Store.Root}");
        return failures == 0 ? 0 : 1;
    }

    private static async Task StopIfPresent(LaunchItem item)
    {
        var reply = await Ipc.SendAsync(new("attempt", Guid.NewGuid(), Attempt: item.Id, Digest: Store.Digest(item)));
        if (reply.Ok && reply.Entries is { Length: 1 } && !Store.IsTerminal(reply.Entries[0])) await ManagedTaskStop.StopAsync(item.Id);
    }

    private static Native.ExtendedLimits ReadLimits(Job job)
    {
        var size = Marshal.SizeOf<Native.ExtendedLimits>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Native.Check(Native.QueryInformationJobObject(job.Handle, 9, buffer, (uint)size, IntPtr.Zero));
            return Marshal.PtrToStructure<Native.ExtendedLimits>(buffer);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void CleanupCustody()
    {
        try
        {
            using var root = new Job(Store.RootJob, openOnly: true);
            using var document = JsonDocument.Parse(File.ReadAllText(Store.FilePath("custody.json")));
            var record = document.RootElement;
            using var custody = Process.GetProcessById(record.GetProperty("Pid").GetInt32());
            _ = custody.Handle;
            if (record.GetProperty("BootId").GetString() == Store.BootId() && root.Members().Length == 0
                && string.Equals(custody.MainModule?.FileName, Store.WorkerPath, StringComparison.OrdinalIgnoreCase)
                && Math.Abs((custody.StartTime.ToUniversalTime() - record.GetProperty("Started").GetDateTimeOffset().UtcDateTime).TotalSeconds) < 2)
            { custody.Kill(); custody.WaitForExit(3000); }
        }
        catch (Exception error) when (error is IOException or ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    private sealed record FixtureEvidence(int Pid, ulong Bytes, string? GuardPipe, string[] Arguments);
    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
}
