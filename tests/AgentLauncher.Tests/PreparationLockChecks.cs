using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class PreparationLockChecks
{
    public static void Run(Action<string, Action> test, string temp)
    {
        var root = Path.Combine(temp, "preparation-locks");
        Directory.CreateDirectory(root);
        WorkspaceIdentity Repository(string name)
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.Combine(path, ".git"));
            return PhysicalDirectory.Workspace(path);
        }
        WorkspaceIdentity Linked(WorkspaceIdentity repository, string name)
        {
            var path = Path.Combine(root, name);
            var metadata = Path.Combine(repository.Path, ".git", "worktrees", name);
            Directory.CreateDirectory(path);
            Directory.CreateDirectory(metadata);
            File.WriteAllText(Path.Combine(path, ".git"), "gitdir: " + Path.GetRelativePath(path, metadata) + "\n");
            File.WriteAllText(Path.Combine(metadata, "commondir"), "../..\n");
            return PhysicalDirectory.Workspace(path);
        }
        void Check(string name, Func<Task> action) => test(name, () => action().GetAwaiter().GetResult());

        Check("F09 independent repositories acquire preparation ownership concurrently", async () =>
        {
            var first = Repository("independent-a");
            var second = Repository("independent-b");
            using var firstLease = await PreparationLocks.AcquireAsync([first], "independent-a", default);
            using var secondLease = await PreparationLocks.AcquireAsync([second], "independent-b", default).WaitAsync(TimeSpan.FromSeconds(3));
        });

        Check("F09 preparation waits per repository while independent records progress and replay atomically", async () =>
        {
            var first = Repository("prepare-a");
            var second = Repository("prepare-b");
            Draft DraftFor(WorkspaceIdentity workspace) => new()
            {
                Project = workspace.Path,
                DirectoryMode = "shared",
                Slots = [new Slot { Enabled = true, AgentId = "chipdeck", Profiles = new() { ["chipdeck"] = new AgentProfile { Executable = Environment.ProcessPath!, Arguments = ["--hold", "1"] } } }]
            };
            var firstDraft = DraftFor(first);
            var secondDraft = DraftFor(second);
            using var owner = await PreparationLocks.AcquireAsync([first], "preparation-owner", default);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var preparer = new WorkspacePreparer();
            var firstPreparation = preparer.PrepareAsync(firstDraft, _ => { }, _ => Task.FromResult(false), deadline.Token);
            var duplicatePreparation = preparer.PrepareAsync(firstDraft, _ => { }, _ => Task.FromResult(false), deadline.Token);
            Assert(!firstPreparation.IsCompleted && !duplicatePreparation.IsCompleted, "PrepareAsync did not wait for repository ownership");
            var independent = await preparer.PrepareAsync(secondDraft, _ => { }, _ => Task.FromResult(false), deadline.Token);
            Assert(independent.Single().Workspace.Key == second.Key && !firstPreparation.IsCompleted, "independent preparation was serialized behind another repository");
            owner.Dispose();
            var prepared = await Task.WhenAll(firstPreparation, duplicatePreparation);
            Assert(prepared.All(plans => plans.Single().Workspace.Key == first.Key), "concurrent preparation changed workspace identity");
            Assert(prepared[0].Single().Id != prepared[1].Single().Id, "record replay reused a launch authorization");
            var records = Directory.GetFiles(Store.FilePath("preparations"), "*.json")
                .Select(path => Store.Read<PreparationRecord>(path)!)
                .Where(record => record.Original.Any(plan => plan.SourceSlotId == firstDraft.Slots[0].Id || plan.SourceSlotId == secondDraft.Slots[0].Id)).ToArray();
            Assert(records.Length == 2 && records.All(record => record.Original.Count == 1), "preparation records were duplicated or overwritten");
        });

        Check("F09 linked worktrees share repository ownership and cancellation preserves the owner", async () =>
        {
            var repository = Repository("linked-main");
            var linked = Linked(repository, "linked-child");
            Assert(repository.Key != linked.Key, "fixture did not create distinct workspace identities");
            Assert(PreparationLocks.RepositoryIdentity(repository).Key == PreparationLocks.RepositoryIdentity(linked).Key, "linked worktree did not resolve common Git metadata");
            using var owner = await PreparationLocks.AcquireAsync([repository], "linked-main", default);
            using var cancel = new CancellationTokenSource();
            var waiting = PreparationLocks.AcquireAsync([linked], "linked-child", cancel.Token);
            Assert(!waiting.IsCompleted, "same repository did not wait for its owner");
            cancel.Cancel();
            await Cancelled(waiting);
            using var retryCancel = new CancellationTokenSource();
            var retry = PreparationLocks.AcquireAsync([linked], "linked-child", retryCancel.Token);
            Assert(!retry.IsCompleted, "cancelling a waiter released the live owner");
            owner.Dispose();
            using var acquired = await retry.WaitAsync(TimeSpan.FromSeconds(3));
        });

        Check("F09 reversed multi-repository batches acquire in one order without deadlock", async () =>
        {
            var repositories = new[] { Repository("ordered-a"), Repository("ordered-b") }
                .OrderBy(workspace => PreparationLocks.RepositoryIdentity(workspace).Key, StringComparer.Ordinal).ToArray();
            using var blocker = await PreparationLocks.AcquireAsync([repositories[1]], "order-blocker", default);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            async Task Prepare(IEnumerable<WorkspaceIdentity> sources, string digest)
            {
                using var lease = await PreparationLocks.AcquireAsync(sources, digest, deadline.Token);
            }
            var first = Prepare(repositories.Reverse(), "order-first");
            var second = Prepare(repositories, "order-second");
            Assert(!first.IsCompleted && !second.IsCompleted, "multi-repository batch ignored an existing owner");
            blocker.Dispose();
            await Task.WhenAll(first, second);
        });

        Check("F09 cancelling a partial multi-repository acquisition releases its earlier locks", async () =>
        {
            var repositories = new[] { Repository("partial-a"), Repository("partial-b") }
                .OrderBy(workspace => PreparationLocks.RepositoryIdentity(workspace).Key, StringComparer.Ordinal).ToArray();
            using var blocker = await PreparationLocks.AcquireAsync([repositories[1]], "partial-blocker", default);
            using var cancel = new CancellationTokenSource();
            var waiting = PreparationLocks.AcquireAsync(repositories, "partial-batch", cancel.Token);
            Assert(!waiting.IsCompleted, "partial acquisition fixture did not wait");
            cancel.Cancel();
            await Cancelled(waiting);
            using var retry = await PreparationLocks.AcquireAsync([repositories[0]], "partial-retry", default).WaitAsync(TimeSpan.FromSeconds(3));
        });

        Check("F09 matching preparation records serialize even when source identities differ", async () =>
        {
            var first = Repository("record-a");
            var second = Repository("record-b");
            using var owner = await PreparationLocks.AcquireAsync([first], "same-record", default);
            using var cancel = new CancellationTokenSource();
            var waiting = PreparationLocks.AcquireAsync([second], "same-record", cancel.Token);
            Assert(!waiting.IsCompleted, "matching preparation record allowed concurrent read-modify-write");
            cancel.Cancel();
            await Cancelled(waiting);
        });

        Check("F09 a Git metadata replacement while waiting rejects before preparation writes", async () =>
        {
            var repository = Repository("replace-main");
            var linked = Linked(repository, "replace-child");
            using var owner = await PreparationLocks.AcquireAsync([repository], "replace-main", default);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var waiting = PreparationLocks.AcquireAsync([linked], "replace-child", cancel.Token);
            Assert(!waiting.IsCompleted, "replacement fixture did not wait");
            var replacement = Repository("replace-other");
            File.WriteAllText(Path.Combine(linked.Path, ".git"), "gitdir: " + Path.Combine(replacement.Path, ".git") + "\n");
            owner.Dispose();
            try { using var unexpected = await waiting; throw new Exception("changed Git identity was adopted after waiting"); }
            catch (IOException) { }
        });

        test("F09 malformed Git pointers fail closed and direct directories keep physical identity", () =>
        {
            var plain = Path.Combine(root, "plain");
            Directory.CreateDirectory(plain);
            var workspace = PhysicalDirectory.Workspace(plain);
            Assert(PreparationLocks.RepositoryIdentity(workspace).Key == workspace.Key, "plain workspace lost physical identity");
            File.WriteAllText(Path.Combine(plain, ".git"), "not a gitdir pointer\n");
            try { PreparationLocks.RepositoryIdentity(workspace); throw new Exception("malformed Git metadata was ignored"); }
            catch (IOException) { }
        });
    }

    public static async Task RunCommandAsync(Func<string, Func<Task>, Task> test, string cwd)
    {
        await test("F09 legacy task preparation uses current unlimited Git authority and preserves the Agent policy", async () =>
        {
            var configurationPath = Store.FilePath("configuration.json");
            var original = Store.Read<Configuration>(configurationPath) ?? throw new IOException("integration configuration missing");
            var root = Path.Combine(cwd, "preparation-authority-" + Guid.NewGuid().ToString("N"));
            var source = Path.Combine(root, "source");
            var destination = Path.Combine(root, "worktrees");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(destination);
            var git = Commands.FindExe("git.exe") ?? throw new IOException("Git is required for preparation authority checks");
            var current = new Configuration();
            current.Draft.Project = source;
            current.Draft.Revision = original.Draft.Revision + 17;
            current.Draft.Resource = new ResourceSettings();
            var preparationPaths = Files("preparations");
            var workspacePaths = Files("workspaces");
            try
            {
                Store.Save(configurationPath, current);
                async Task Git(params string[] arguments)
                {
                    var result = await ControlledCommand.RunAsync(new(git, arguments, "exe"), source);
                    Assert(result.Code == 0, "fixture Git command failed: " + result.Error);
                }
                await Git("init");
                await File.WriteAllTextAsync(Path.Combine(source, "baseline.txt"), "committed fixture");
                await Git("add", "baseline.txt");
                await Git("-c", "user.name=Launcher Test", "-c", "user.email=test@example.invalid", "commit", "-m", "fixture");
                var before = (await Ipc.SendAsync(new("status", Guid.NewGuid()))).Entries?.Select(entry => entry.Plan.Id).ToHashSet() ?? [];
                var draft = new Draft
                {
                    Project = source,
                    DirectoryMode = "isolated",
                    Revision = current.Draft.Revision - 1,
                    Resource = new ResourceSettings { Mode = "practical", CpuRate = ResourcePolicy.DefaultCpuRate },
                    Slots = [new Slot { Enabled = true, AgentId = "chipdeck", Profiles = new() { ["chipdeck"] = new AgentProfile { Executable = Environment.ProcessPath!, Arguments = ["--hold", "1"] } } }]
                };
                var plans = await new WorkspacePreparer(destination, _ => (100 * ResourcePolicy.GiB, 80 * ResourcePolicy.GiB)).PrepareAsync(draft, _ => { }, _ => Task.FromResult(false), default, forceIsolated: true);
                Assert(plans.Single().ResourceMode == "practical" && plans.Single().Budget == ResourcePolicy.DefaultJobMemoryLimit,
                    "current Git policy replaced the Agent's frozen resource policy");
                Assert(File.Exists(Path.Combine(plans.Single().Cwd, ".git")), "legacy task worktree was not prepared");
                var entries = (await Ipc.SendAsync(new("status", Guid.NewGuid()))).Entries?.Where(entry => entry.Plan.Kind == "git" && !before.Contains(entry.Plan.Id)).ToArray() ?? [];
                Assert(entries.Length > 0 && entries.All(entry => entry.Plan is { Budget: 0, PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode }),
                    "preparation retained the legacy Git memory cap under current unlimited authority");
            }
            finally
            {
                Store.Save(configurationPath, original);
                foreach (var path in Files("preparations").Except(preparationPaths).Concat(Files("workspaces").Except(workspacePaths)))
                {
                    File.Delete(path);
                    File.Delete(path + ".bak");
                }
            }
        });

        static HashSet<string> Files(string directory) => Directory.Exists(Store.FilePath(directory))
            ? Directory.GetFiles(Store.FilePath(directory), "*.json").ToHashSet() : [];
    }

    private static async Task Cancelled(Task<IDisposable> task)
    {
        try { using var unexpected = await task.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("cancelled preparation acquired ownership"); }
        catch (OperationCanceledException) { }
    }

    private static void Assert(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}
