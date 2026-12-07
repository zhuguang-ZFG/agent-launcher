using System.Text.Json;
using AgentLauncher.Core;

internal static class UnlimitedResourceChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("ACC-U01 new local settings disable Agent and Git memory limits and preserve optional CPU", () =>
        {
            var settings = new ResourceSettings { CpuRate = 2500, Pool = ResourcePolicy.PoolShared,
                PoolMemoryLimit = 6 * ResourcePolicy.GiB, PhysicalFloorOverride = 4 * ResourcePolicy.GiB };
            var policy = ResourcePolicy.SnapshotFor(settings, 0, 0);
            Assert(settings.Mode == ResourcePolicy.UnlimitedMode, "new settings retained a limited default");
            Assert(policy.JobMemoryLimit == 0 && policy.PlanningBytes == 0 && policy.PhysicalFloor == 0 && policy.CommitFloor == 0,
                "legacy memory settings leaked into the effective policy");
            Assert(policy.PoolMode == ResourcePolicy.PoolIndependent && policy.PoolMemoryLimit == 0, "unlimited policy retained a memory pool");
            Assert(policy.CpuRate == 2500 && policy.GitJobMemoryLimit == 0
                && policy.GitPlanningBytes == 0, "optional CPU changed or Git cap remained");
            Assert(settings.Pool == ResourcePolicy.PoolShared && settings.PoolMemoryLimit == 6 * ResourcePolicy.GiB,
                "snapshot mutated preserved configuration");
            ResourcePolicy.ValidateSnapshot(policy, 0, 0);
        });

        test("ACC-U02 schema 2 migration disables editable memory policy and preserves frozen history", () =>
        {
            var settings = new ResourceSettings { Mode = "conservative", JobMemoryLimit = 4 * ResourcePolicy.GiB,
                PlanningBytes = ResourcePolicy.GiB, PhysicalFloorOverride = 2 * ResourcePolicy.GiB,
                CommitFloorOverride = 3 * ResourcePolicy.GiB, CpuRate = 2500,
                Pool = ResourcePolicy.PoolShared, PoolMemoryLimit = 6 * ResourcePolicy.GiB };
            var frozen = ResourcePolicy.SnapshotFor(settings, 16 * ResourcePolicy.GiB, 32 * ResourcePolicy.GiB);
            var frozenBytes = JsonSerializer.Serialize(frozen);
            var draft = new Draft { SchemaVersion = 2, Revision = 8, Project = "preserved", Resource = settings.Copy() };
            var config = new Configuration { SchemaVersion = 2, Draft = draft, LastEdited = draft.Copy(), Templates = new() { ["saved"] = draft.Copy() } };
            var accepted = ConfigurationCompatibility.Accept(config);
            Assert(accepted.SchemaVersion == ConfigurationCompatibility.CurrentSchemaVersion, "configuration schema did not advance");
            foreach (var migrated in new[] { accepted.Draft, accepted.LastEdited!, accepted.Templates["saved"] })
            {
                Assert(migrated.SchemaVersion == ConfigurationCompatibility.CurrentSchemaVersion && migrated.Resource.Mode == ResourcePolicy.UnlimitedMode,
                    "nested draft retained memory enforcement");
                var legacy = migrated.Resource.Copy(); legacy.Mode = settings.Mode;
                Assert(JsonSerializer.Serialize(legacy) == JsonSerializer.Serialize(settings), "migration erased legacy settings");
                Assert(migrated.Revision == 8 && migrated.Project == "preserved", "migration changed user metadata");
            }
            Assert(JsonSerializer.Serialize(frozen) == frozenBytes && settings.Mode == "conservative", "migration rewrote an existing frozen policy");
            Assert(ResourcePolicy.Evaluate(Sample(0, 0), frozen, [], []).Kind == AdmissionKind.Deny,
                "legacy conservative policy no longer retains its semantics");
        });

        test("ACC-U03 absent stale or exhausted telemetry cannot block unlimited local starts", () =>
        {
            var policy = Unlimited();
            var requested = ResourcePolicy.BudgetOf(Plan());
            foreach (var sample in new MemorySnapshot?[] { null, Sample(0, 0), Sample(0, 0) with { At = DateTimeOffset.UtcNow.AddMinutes(-1) },
                new(0, 0, 0, 0, double.NaN, DateTimeOffset.UtcNow) })
            {
                var decision = ResourcePolicy.Evaluate(sample!, policy, [], [requested]);
                Assert(decision.Launchable && !decision.Advisory, "memory telemetry blocked or warned on an unlimited start");
                Assert(decision.PlanningRequested == 0 && decision.CapSumRequested == 0 && decision.PhysicalFloor == 0
                    && decision.CommitFloor == 0 && decision.SoftCap == 0, "unlimited admission charged a legacy memory reserve");
                Assert(decision.SampleValid == ResourcePolicy.IsSampleValid(sample), "telemetry validity was fabricated");
            }
        });

        test("ACC-U04 unlimited zero budgets require explicit mode and reject pools or malformed policy", () =>
        {
            var policy = Unlimited();
            var plan = Plan();
            ResourcePolicy.ValidateLaunchItem(plan, policy, 0);
            foreach (var invalid in new[] { plan with { ResourceMode = null }, plan with { ResourceMode = "practical" },
                plan with { Budget = ResourcePolicy.GiB }, plan with { PlanningBytes = null }, plan with { PlanningBytes = 1 },
                plan with { PoolId = Guid.NewGuid() }, plan with { AgentId = null } })
                Reject(() => ResourcePolicy.ValidateLaunchItem(invalid, policy, 16 * ResourcePolicy.GiB));
            var limited = ResourcePolicy.SnapshotFor(new() { Mode = "practical" }, 16 * ResourcePolicy.GiB, 32 * ResourcePolicy.GiB);
            Reject(() => ResourcePolicy.ValidateLaunchItem(plan, limited, 16 * ResourcePolicy.GiB));
            Reject(() => ResourcePolicy.ValidateLaunchItem(plan with { ResourceMode = "practical" }, limited, 16 * ResourcePolicy.GiB));
            foreach (var invalid in new[] { policy with { CpuRate = 1 }, policy with { GitJobMemoryLimit = ResourcePolicy.GiB },
                policy with { GitPlanningBytes = 1 }, policy with { JobMemoryLimit = ResourcePolicy.GiB }, policy with { PlanningBytes = 1 },
                policy with { PhysicalFloor = 1 }, policy with { CommitFloor = 1 }, policy with { PoolMode = ResourcePolicy.PoolShared },
                policy with { PoolMemoryLimit = ResourcePolicy.GiB } })
                Reject(() => ResourcePolicy.ValidateSnapshot(invalid, 16 * ResourcePolicy.GiB, 32 * ResourcePolicy.GiB));
            var git = plan with { Kind = "git", Budget = 0, PlanningBytes = 0 };
            ResourcePolicy.ValidateLaunchItem(git, policy, 0);
            Reject(() => ResourcePolicy.ValidateLaunchItem(git with { Budget = ResourcePolicy.GiB }, policy, 0));
            Reject(() => ResourcePolicy.ValidateLaunchItem(git with { ResourceMode = null }, policy, 0));
            Assert(ResourcePolicy.BudgetOf(git).Unlimited, "unlimited Git was accounted as legacy capped work");
        });

        test("ACC-U05 mixed accounting keeps unlimited zeros and legacy default reserves distinct", () =>
        {
            var unlimited = ResourcePolicy.BudgetOf(Plan());
            var restored = JsonSerializer.Deserialize<BudgetItem>(JsonSerializer.Serialize(unlimited))!;
            Assert(restored.Unlimited && restored.PlanningBytes == 0 && restored.JobMemoryLimit == 0, "unlimited budget identity did not round-trip");
            var legacy = new BudgetItem(Guid.NewGuid(), "agent", 0, 0);
            Assert(!JsonSerializer.Serialize(legacy).Contains("Unlimited"), "legacy budget serialization changed unnecessarily");
            var git = new BudgetItem(Guid.NewGuid(), "git", 0, 0);
            var limited = ResourcePolicy.SnapshotFor(new() { Mode = "practical" }, 16 * ResourcePolicy.GiB, 32 * ResourcePolicy.GiB);
            foreach (var policy in new[] { Unlimited(), limited })
            {
                var decision = ResourcePolicy.Evaluate(Sample(12 * ResourcePolicy.GiB, 24 * ResourcePolicy.GiB), policy, [legacy, git], [restored]);
                Assert(decision.PlanningRequested == 0 && decision.CapSumRequested == 0, "unlimited budget became a default cap");
                Assert(decision.PlanningReserved == ResourcePolicy.DefaultPlanningBytes + ResourcePolicy.DefaultGitPlanningBytes
                    && decision.CapSumReserved == ResourcePolicy.DefaultJobMemoryLimit + ResourcePolicy.GitJobMemoryLimit,
                    "historical or Git budget was erased");
            }
        });

        test("ACC-U06 unlimited drafts ignore inactive memory fields but still validate CPU and slots", () =>
        {
            var draft = new Draft { Resource = new() { JobMemoryLimit = 0, PlanningBytes = ulong.MaxValue,
                PhysicalFloorOverride = 0, CommitFloorOverride = ulong.MaxValue, Pool = "legacy-unused", PoolMemoryLimit = 0 } };
            draft.Validate();
            ResourcePolicy.ValidateSettings(draft.Resource, 0, 0);
            draft.Resource.CpuRate = 1;
            Reject(draft.Validate);
            Reject(() => ResourcePolicy.ValidateSettings(draft.Resource, 0, 0));
            draft.Resource.CpuRate = ResourcePolicy.DefaultCpuRate;
            draft.Slots[0].AgentId = "unsupported";
            Reject(draft.Validate);
        });

        test("ACC-U07 unlimited diagnostics and long-task helper do not restore memory caps", () =>
        {
            var memory = new JobMemoryEvidence(0, 3 * ResourcePolicy.GiB);
            var text = ExitDiagnostics.MemoryText(memory);
            Assert(text.Contains("3072 MiB") && text.Contains("未设置内存上限") && !text.Contains("接近")
                && !text.Contains("上限 0") && !ExitDiagnostics.NearLimit(memory), "unlimited peak was presented as a cap breach");
            var draft = new Draft { Slots = [new() { AgentId = "chipdeck", Enabled = true }] };
            Assert(!LongTaskResources.Suggested(draft), "unlimited ChipDeck was offered a limited profile");
            var next = LongTaskResources.Create(draft.Resource);
            Assert(next.Mode == ResourcePolicy.UnlimitedMode && !ReferenceEquals(next, draft.Resource), "long-task helper restored a memory limit");
            Assert(ResourcePolicy.SnapshotFor(next, 0, 0).JobMemoryLimit == 0, "long-task helper changed effective cap");
        });

        test("ACC-U09 unlimited memory retains fresh CPU busy advice independently of memory readings", () =>
        {
            var exhausted = Sample(0, 0) with { CpuPercent = 80 };
            var busy = ResourcePolicy.Evaluate(exhausted, Unlimited(), [], []);
            Assert(busy.Launchable && busy.Advisory, "fresh CPU busy advice changed practical launch behavior");
            Assert(ResourcePolicy.Evaluate(exhausted with { Total = 0, CommitLimit = 0 }, Unlimited(), [], []).Advisory,
                "invalid memory reading erased a valid CPU busy signal");
            Assert(!ResourcePolicy.Evaluate(exhausted with { At = DateTimeOffset.UtcNow.AddMinutes(-1) }, Unlimited(), [], []).Advisory,
                "stale CPU telemetry produced advice");
        });
    }

    private static ResourcePolicySnapshot Unlimited() => ResourcePolicy.SnapshotFor(new(), 0, 0);
    private static MemorySnapshot Sample(ulong physical, ulong commit) =>
        new(16 * ResourcePolicy.GiB, physical, 32 * ResourcePolicy.GiB, commit, 10, DateTimeOffset.UtcNow);
    private static LaunchItem Plan() => new(Guid.NewGuid(), Guid.NewGuid(), 1, "local", @"C:\project", new(@"C:\project", "local"),
        true, new("agent.exe", [], "exe"), 0, PlanningBytes: 0, ResourceMode: ResourcePolicy.UnlimitedMode, AgentId: "chipdeck");
    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("invalid resource contract was accepted");
    }
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
