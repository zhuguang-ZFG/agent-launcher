using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Tests;

internal static class ProjectLaunchListChecks
{
    public static void Run(Action<string, Action> test)
    {
        void Assert(bool value, string message) { if (!value) throw new Exception(message); }
        string Snapshot(Draft draft) => JsonSerializer.Serialize(draft);
        void RefusedWithoutMutation(Draft source, IReadOnlyList<string> folders, string agent = "codex")
        {
            var before = Snapshot(source);
            Exception? failure = null;
            try { ProjectLaunchList.AddFolders(source, folders, agent); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException) { failure = error; }
            Assert(failure is not null && Snapshot(source) == before, "invalid addition succeeded or changed source");
        }

        test("F04 project list adds two independent folders and reuses the enabled placeholder", () =>
        {
            var source = new Draft { Revision = 17 };
            var before = Snapshot(source);
            var next = ProjectLaunchList.AddFolders(source, [@"C:\work\项目 A", @"D:\work\api"], "codex");
            var selected = next.Slots.Where(slot => slot.Enabled).ToArray();
            Assert(selected.Length == 2 && selected.Select(slot => slot.Directory).SequenceEqual(new[] { @"C:\work\项目 A", @"D:\work\api" }), "folders did not become two selected projects");
            Assert(selected[0].Id == source.Slots[0].Id && selected.All(slot => slot.AgentId == "codex" && !slot.RequiresDirectory), "default enabled slot not reused or Agent not inherited");
            Assert(next.Slots.Count == source.Slots.Count && ProjectLaunchList.VisibleSlots(next).Count == 2, "unused defaults became extra projects");
            Assert(next.Revision == 17 && next.Project == source.Project && Snapshot(source) == before, "addition changed source or revision");
            var reordered = new Draft { Slots = [new(), new() { Enabled = true }] };
            var filled = ProjectLaunchList.AddFolders(reordered, [@"C:\only"], "codex");
            Assert(!filled.Slots[0].Enabled && filled.Slots[1].Id == reordered.Slots[1].Id && filled.Slots[1].Directory == @"C:\only", "disabled blank was reused before the enabled placeholder");
        });

        test("F04 adding folders completes an enabled custom Agent row without changing its configuration", () =>
        {
            var configured = new Slot
            {
                Enabled = true, AgentId = "codex", CustomName = "接口开发", Note = "保留这份配置",
                Profiles = new()
                {
                    ["codex"] = new() { Executable = "custom-codex.exe", Arguments = ["--model", "custom model", ""] },
                    ["omp"] = new() { Executable = "custom-omp.exe", Arguments = ["--continue"] }
                }
            };
            var source = new Draft { Revision = 23, Slots = [new(), configured, new() { RequiresDirectory = true }, new() { RemoteHostId = Guid.NewGuid(), RemoteDirectory = "/srv/keep" }] };
            var before = Snapshot(source);
            var next = ProjectLaunchList.AddFolders(source, [@"C:\first", @"D:\second"], "claude");
            var expected = configured.Copy(); expected.Directory = @"C:\first";
            Assert(JsonSerializer.Serialize(next.Slots[1]) == JsonSerializer.Serialize(expected), "selected custom Agent row was not filled first or its configuration changed");
            Assert(next.Slots[0].Directory == @"D:\second" && next.Slots[0].AgentId == "claude" && next.Slots[0].Enabled, "unused blank did not use the preferred Agent for the next folder");
            Assert(next.Slots.Count == source.Slots.Count && next.Slots.Count(slot => slot.Enabled) == 2 && next.Slots.Where(slot => slot.Enabled).All(slot => slot.Directory.Length > 0), "enabled unassigned row still blocks launch");
            Assert(JsonSerializer.Serialize(next.Slots[2]) == JsonSerializer.Serialize(source.Slots[2]) && JsonSerializer.Serialize(next.Slots[3]) == JsonSerializer.Serialize(source.Slots[3]), "unresolved or remote row was overwritten");
            Assert(next.Revision == source.Revision && next.Project == source.Project && Snapshot(source) == before, "filling a configured row changed source or revision");
        });

        test("F04 project list preserves an existing inherited project", () =>
        {
            var source = new Draft { Project = @"C:\work\first" };
            var first = JsonSerializer.Serialize(source.Slots[0]);
            var next = ProjectLaunchList.AddFolders(source, [@"D:\work\second"], "claude");
            Assert(next.Project == source.Project && JsonSerializer.Serialize(next.Slots[0]) == first, "adding a project repointed the inherited first project");
            Assert(next.Slots.Count(slot => slot.Enabled) == 2 && next.Slots[1].Directory == @"D:\work\second", "new project not added beside existing project");
            Assert(ProjectLaunchList.VisibleSlots(source).Count == 1 && ProjectLaunchList.VisibleSlots(next).Count == 2, "global project exposed unused defaults");
        });

        test("F12 project list preserves custom remote and unresolved configurations", () =>
        {
            var source = new Draft
            {
                Slots =
                [
                    new() { Enabled = true, Directory = @"C:\work\local", AgentId = "codex", CustomName = "前端", Note = "keep", Profiles = new() { ["codex"] = new() { Executable = "custom.exe", Arguments = ["", "two\nlines"] } } },
                    new() { AgentId = "claude", RemoteHostId = Guid.NewGuid(), RemoteDirectory = "/srv/project", Profiles = new() { ["codex"] = new() { Executable = "remote-only" } } },
                    new() { RequiresDirectory = true },
                    new() { Profiles = new() { ["omp"] = new() } }
                ]
            };
            var originals = source.Slots.Select(slot => JsonSerializer.Serialize(slot)).ToArray();
            var next = ProjectLaunchList.AddFolders(source, [@"D:\work\new"], "codex");
            Assert(next.Slots.Take(4).Select(slot => JsonSerializer.Serialize(slot)).SequenceEqual(originals), "existing configured slots were reused or edited");
            Assert(next.Slots.Count == 5 && next.Slots[^1].Id != Guid.Empty && source.Slots.All(slot => slot.Id != next.Slots[^1].Id), "new project did not get independent identity");
            Assert(ProjectLaunchList.VisibleSlots(next).Count == 5, "configured disabled rows were hidden");
        });

        test("F15 new projects inherit a local current profile without sharing mutable arguments", () =>
        {
            var local = new Slot { Enabled = true, AgentId = "codex", Directory = @"C:\work\first", Profiles = new() { ["codex"] = new() { Executable = "chosen.exe", Arguments = ["--model", "space value", ""] } } };
            var source = new Draft
            {
                Slots =
                [
                    new() { AgentId = "codex", RemoteHostId = Guid.NewGuid(), Profiles = new() { ["codex"] = new() { Executable = "remote.exe" } } },
                    new() { AgentId = "codex", Profiles = new() { ["codex"] = new() { Executable = "disabled.exe" } } },
                    local
                ]
            };
            var next = ProjectLaunchList.AddFolders(source, [@"C:\work\second", @"C:\work\third"], "codex");
            var second = next.Slots[^2]; var third = next.Slots[^1];
            Assert(second.Current.Executable == "chosen.exe" && third.Current.Arguments.SequenceEqual(local.Current.Arguments), "wrong profile inherited or literal arguments changed");
            second.Current.Arguments[1] = "changed"; second.Current.Executable = "changed.exe";
            Assert(local.Current.Arguments[1] == "space value" && next.Slots[2].Current.Executable == "chosen.exe" && third.Current.Arguments[1] == "space value", "profile changes leaked between projects");
            var roundTrip = JsonSerializer.Deserialize<Draft>(JsonSerializer.Serialize(next))!;
            roundTrip.Validate();
            Assert(roundTrip.Slots.Select(slot => slot.Id).SequenceEqual(next.Slots.Select(slot => slot.Id)) && roundTrip.Slots[^1].Directory == @"C:\work\third", "saved project list lost identities or directories");
        });

        test("F04 duplicate folders do not duplicate or enable an existing disabled project", () =>
        {
            var source = new Draft { Project = @"C:\work\first", Slots = [new() { Enabled = true }, new() { Directory = @"D:\work\second", AgentId = "codex" }] };
            var next = ProjectLaunchList.AddFolders(source, [@"c:\WORK\first\", "D:/work/SECOND", @"E:\third", @"e:\THIRD\"], "codex");
            Assert(next.Slots.Count == 3 && next.Slots.Count(slot => slot.Enabled) == 2, "duplicate inputs created extra rows");
            Assert(!next.Slots[1].Enabled && next.Slots[1].Directory == source.Slots[1].Directory, "duplicate input enabled an existing disabled project");
            Assert(next.Slots[^1].Directory == @"E:\third", "first unique folder spelling was not retained");
        });

        test("F04 local folders with empty or stale remote directories still deduplicate", () =>
        {
            foreach (var remoteDirectory in new[] { "", "/srv/previous-project" })
            {
                var source = new Draft
                {
                    Slots =
                    [
                        new() { Enabled = true, Directory = @"C:\work\first", RemoteDirectory = remoteDirectory },
                        new() { Directory = @"D:\work\second", RemoteDirectory = remoteDirectory },
                        new() { Directory = @"E:\work\remote-mirror", RemoteHostId = Guid.NewGuid(), RemoteDirectory = remoteDirectory }
                    ]
                };
                var before = Snapshot(source);
                var next = ProjectLaunchList.AddFolders(source, [@"c:\WORK\first\", "D:/work/SECOND", @"E:\work\remote-mirror"], "codex");
                Assert(next.Slots.Count == 4 && next.Slots.Take(3).Select(slot => JsonSerializer.Serialize(slot)).SequenceEqual(source.Slots.Select(slot => JsonSerializer.Serialize(slot))), "local duplicate changed an existing row or produced another row");
                Assert(next.Slots[^1].Directory == @"E:\work\remote-mirror" && next.Slots[^1].RemoteHostId is null && next.Slots[^1].Enabled, "a remote row incorrectly suppressed a local project");
                Assert(Snapshot(source) == before, "deduplication mutated the source");
            }
        });

        test("F04 adding and starting an equivalent saved folder reuses its original local identity", () =>
        {
            var inherited = new Slot { Enabled = true };
            var saved = new Slot { Directory = "D:/work/api/", AgentId = "codex", RemoteDirectory = "" };
            var remote = new Slot { Directory = @"D:\work\api", RemoteHostId = Guid.NewGuid(), RemoteDirectory = "/srv/api" };
            var source = new Draft { Project = "C:/work/inherited/", Slots = [inherited, saved, remote, new()] };
            var before = Snapshot(source);
            var folders = new[] { @"c:\WORK\inherited", @"d:\WORK\api" };
            var next = ProjectLaunchList.AddFolders(source, folders, "codex");
            var selected = ProjectLaunchList.LocalSlotsForFolders(next, folders);
            Assert(Snapshot(next) == before && Snapshot(source) == before, "equivalent folders changed or duplicated the saved configuration");
            Assert(selected.Select(slot => slot.Id).SequenceEqual(new[] { inherited.Id, saved.Id }), "launch selection lost an equivalent folder or included a remote/unused inherited row");
            Assert(!selected[1].Enabled && selected[1].Directory == saved.Directory, "launch selection mutated the saved checkbox or path spelling");
            Assert(ProjectLaunchList.LocalSlotsForFolders(next, [@"D:\work\api\", "d:/work/API"]).Select(slot => slot.Id).SequenceEqual(new[] { saved.Id }), "duplicate equivalent selections duplicated the attempt source");
        });

        test("F15 local profiles with empty or stale remote directories are inherited independently", () =>
        {
            foreach (var remoteDirectory in new[] { "", "/srv/previous-project" })
            {
                var local = new Slot
                {
                    Enabled = true, AgentId = "codex", Directory = @"C:\work\first", RemoteDirectory = remoteDirectory,
                    Profiles = new() { ["codex"] = new() { Executable = "local-codex.exe", Arguments = ["--model", "local model", ""] } }
                };
                var source = new Draft
                {
                    Slots =
                    [
                        new() { Enabled = true, AgentId = "codex", Directory = @"C:\work\remote", RemoteHostId = Guid.NewGuid(), RemoteDirectory = remoteDirectory, Profiles = new() { ["codex"] = new() { Executable = "remote-codex.exe", Arguments = ["--remote-only"] } } },
                        local
                    ]
                };
                var before = Snapshot(source);
                var next = ProjectLaunchList.AddFolders(source, [@"C:\work\second", @"C:\work\third"], "codex");
                var second = next.Slots[^2]; var third = next.Slots[^1];
                Assert(second.Current.Executable == "local-codex.exe" && third.Current.Executable == "local-codex.exe" && second.Current.Arguments.SequenceEqual(local.Current.Arguments) && third.Current.Arguments.SequenceEqual(local.Current.Arguments), "local profile was skipped or a remote profile was inherited");
                second.Current.Executable = "changed.exe"; second.Current.Arguments[1] = "changed model";
                Assert(third.Current.Executable == "local-codex.exe" && third.Current.Arguments[1] == "local model" && next.Slots[1].Current.Arguments[1] == "local model" && Snapshot(source) == before, "inherited profiles share mutable state with another project or the source");
            }
        });

        test("F04 enabled local placeholders with stale remote metadata retain their configuration", () =>
        {
            foreach (var remoteDirectory in new[] { "", "/srv/previous-project" })
            {
                var local = new Slot { Enabled = true, AgentId = "codex", RemoteDirectory = remoteDirectory, Profiles = new() { ["codex"] = new() { Executable = "local-codex.exe", Arguments = ["--model", "keep"] } } };
                var remote = new Slot { Enabled = true, RemoteHostId = Guid.NewGuid(), RemoteDirectory = remoteDirectory };
                var source = new Draft { Slots = [remote, local, new()] };
                var before = Snapshot(source);
                var next = ProjectLaunchList.AddFolders(source, [@"C:\work\first"], "claude");
                var expected = local.Copy(); expected.Directory = @"C:\work\first";
                Assert(next.Slots.Count == source.Slots.Count && JsonSerializer.Serialize(next.Slots[1]) == JsonSerializer.Serialize(expected), "local placeholder was skipped or its saved configuration changed");
                Assert(JsonSerializer.Serialize(next.Slots[0]) == JsonSerializer.Serialize(remote) && !next.Slots[2].Enabled && Snapshot(source) == before, "remote placeholder, unused row, or source was changed");
            }
        });

        test("F04 invalid project additions fail atomically", () =>
        {
            var source = new Draft();
            foreach (var invalid in new[] { "", " ", "relative-folder", "C:\\bad\0folder" })
                RefusedWithoutMutation(source, [@"C:\valid", invalid]);
            RefusedWithoutMutation(source, [@"C:\valid"], "retired-agent");
            var noOp = ProjectLaunchList.AddFolders(source, [], "codex");
            Assert(Snapshot(noOp) == Snapshot(source) && !ReferenceEquals(noOp, source), "empty addition is not an independent unchanged draft");
            var legacy = new Draft { Slots = Enumerable.Range(0, 7).Select(index => new Slot { Enabled = true, Directory = @"C:\legacy\p" + index }).ToList() };
            Assert(Snapshot(ProjectLaunchList.AddFolders(legacy, [], "codex")) == Snapshot(legacy), "empty addition rejected an existing over-cap configuration");
        });

        test("F04 selected projects and saved-slot capacity reject overflow atomically", () =>
        {
            var source = new Draft();
            var six = ProjectLaunchList.AddFolders(source, Enumerable.Range(0, WorkbenchLayout.MaxPanes).Select(index => @"C:\work\p" + index).ToArray(), "codex");
            Assert(six.Slots.Count(slot => slot.Enabled) == WorkbenchLayout.MaxPanes, "enabled blank consumed a spurious extra place");
            RefusedWithoutMutation(six, [@"C:\work\overflow"]);
            var five = new Draft { Slots = Enumerable.Range(0, WorkbenchLayout.MaxPanes-1).Select(index => new Slot { Enabled = true, Directory = @"C:\work\existing" + index }).ToList() };
            RefusedWithoutMutation(five, [@"C:\work\six", @"C:\work\seven"]);
            var full = new Draft { Slots = Enumerable.Range(0, ResourcePolicy.MaxSlots).Select(index => new Slot { Directory = @"C:\saved\p" + index }).ToList() };
            RefusedWithoutMutation(full, [@"C:\work\extra"]);
        });

        test("F04 an empty selection retains explicit project rows and one blank placeholder", () =>
        {
            var empty = new Draft(); empty.Slots.ForEach(slot => slot.Enabled = false);
            var visible = ProjectLaunchList.VisibleSlots(empty);
            Assert(visible.Count == 1 && visible[0].Id == empty.Slots[0].Id, "empty selection lost its placeholder or exposed defaults");
            var explicitRows = ProjectLaunchList.AddFolders(empty, [@"C:\one", @"D:\two"], "omp");
            explicitRows.Slots.ForEach(slot => slot.Enabled = false); explicitRows.Validate();
            Assert(ProjectLaunchList.VisibleSlots(explicitRows).Select(slot => slot.Directory).SequenceEqual(new[] { @"C:\one", @"D:\two" }), "deselecting last project hid its saved row");
        });
    }
}
