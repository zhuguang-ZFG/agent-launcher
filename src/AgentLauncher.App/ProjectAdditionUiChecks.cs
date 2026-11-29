#if INTEGRATION_TESTS
using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private void RunProjectAdditionChecks(Action<string, bool> check)
    {
        var previous = config;var previousStatus = status;var previousMode = windowMode;
        try
        {
            check("F04 project addition fixture starts without workbench tiles", workbenchPanes.Count == 0);
            config = new()
            {
                Draft = new()
                {
                    Slots = Enumerable.Range(0, 6).Select(index => new Slot
                    {
                        Enabled = true, AgentId = "codex", Directory = System.IO.Path.Combine(Store.Root, "addition-project-" + index),
                        Profiles = new() { ["codex"] = new() { Arguments = ["--preserved", index.ToString()] } }
                    }).ToList()
                }
            };
            var original = JsonSerializer.Serialize(config, Store.Json);
            ControlEntry Attempt(Slot slot, string state) => new()
            {
                Plan = new(Guid.NewGuid(), Guid.NewGuid(), 1, slot.DisplayName, slot.Directory, new(slot.Directory, slot.Id.ToString()), false,
                    new("fixture.exe", [], "exe"), ResourcePolicy.AgentBudget, SourceSlotId: slot.Id, AgentId: slot.AgentId),
                State = state
            };
            var slots = config.Draft.Slots;
            var entries = slots.Select((slot, index) => Attempt(slot, index == 5 ? "Settled" : "Started")).ToArray();
            status = new(true, "project-addition-fixture", entries);
            windowMode = MainWindowMode.Workbench;
            var available = ProjectAdditionDraft();
            check("F04 workbench addition deselects only a closed project with confirmed terminal attempts",
                available.Slots.Take(5).All(slot => slot.Enabled) && !available.Slots[5].Enabled
                && JsonSerializer.Serialize(config, Store.Json) == original);
            var next = ProjectLaunchList.AddFolders(available, [System.IO.Path.Combine(Store.Root, "replacement-project")], "codex");
            check("F04 a sixth replacement project fits while original saved selection and profiles stay intact",
                next.Slots.Count(slot => slot.Enabled) == WorkbenchLayout.MaxPanes && !next.Slots[5].Enabled
                && next.Slots[^1].Enabled && next.Slots[^1].Directory.EndsWith("replacement-project", StringComparison.Ordinal)
                && next.Slots.Take(6).Select(slot => JsonSerializer.Serialize(slot.Profiles, Store.Json)).SequenceEqual(slots.Select(slot => JsonSerializer.Serialize(slot.Profiles, Store.Json)))
                && JsonSerializer.Serialize(config, Store.Json) == original);

            status = new(true, "project-addition-fixture", [.. entries, Attempt(slots[5], "Started")]);
            check("F04 a newer active attempt preserves a project despite an older terminal attempt", ProjectAdditionDraft().Slots.All(slot => slot.Enabled));
            status = new(true, "project-addition-fixture", entries.Take(5).ToArray());
            check("F04 missing ledger evidence does not release a selected project", ProjectAdditionDraft().Slots.All(slot => slot.Enabled));
            status = new(true, "project-addition-fixture", [.. entries.Take(5), Attempt(slots[5], "Unknown")]);
            check("F04 an unknown project attempt stays selected", ProjectAdditionDraft().Slots.All(slot => slot.Enabled));
            status = new(true, "project-addition-fixture", entries);
            windowMode = MainWindowMode.StartPage;
            check("F04 start-page additions preserve prior selection even after completed attempts", ProjectAdditionDraft().Slots.All(slot => slot.Enabled)
                && JsonSerializer.Serialize(config, Store.Json) == original);
        }
        finally { config = previous;status = previousStatus;windowMode = previousMode; }
    }
}
#endif
