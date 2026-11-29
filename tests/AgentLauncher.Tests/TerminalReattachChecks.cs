using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class TerminalReattachChecks
{
    public static void Run(Action<string, Action> test)
    {
        foreach (var outcome in new[] { "success", "rejected", "save-failed", "timeout" })
        {
            test("R33 external reattach " + outcome + " preserves verified attachment identity", () =>
            {
                var plan = new LaunchItem(Guid.NewGuid(), Guid.NewGuid(), 1, "reattach fixture", Store.Root,
                    new(Store.Root, "reattach-fixture"), false, new("fixture.exe", [], "exe"), ResourcePolicy.AgentBudget,
                    AgentId: "codex", RemoteExecution: new("fixture.invalid", 22, "test", "test", "codex", "/project", [], null, null));
                var path = Store.FilePath(Path.Combine("attempts", plan.Id.ToString("N"), "terminal.json"));
                var capture = Path.Combine(Store.Root, "reattach-capture-" + plan.Id.ToString("N"));
                var previousCapture = Environment.GetEnvironmentVariable("AGENT_LAUNCHER_TERMINAL_FIXTURE");
                var previousExit = Environment.GetEnvironmentVariable("AGENT_LAUNCHER_TERMINAL_FIXTURE_EXIT");
                var original = new TerminalPaneReference(plan.Id, plan.BatchId, 2);
                Store.Save(path, original);
                try
                {
                    Environment.SetEnvironmentVariable("AGENT_LAUNCHER_TERMINAL_FIXTURE", capture);
                    Environment.SetEnvironmentVariable("AGENT_LAUNCHER_TERMINAL_FIXTURE_EXIT", outcome == "timeout" ? null : outcome == "rejected" ? "23" : "0");
                    using var locked = outcome == "save-failed" ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
                    IOException? failure = null;
                    try { Commands.SubmitReattachPane(Environment.ProcessPath!, plan); }
                    catch (IOException error) { failure = error; }
                    finally
                    {
                        // A late Terminal submission may still finish. Let this owned fixture
                        // return naturally; production does not kill it or replay the command.
                        if (outcome == "timeout") File.WriteAllText(Path.Combine(capture, plan.Id.ToString("N") + ".release"), "release");
                    }
                    var actual = Store.Read<TerminalPaneReference>(path);
                    Assert(outcome == "success" ? failure is null : failure is not null, "submission outcome was misreported");
                    if (outcome == "success")
                        Assert(actual is { FocusWindowOnly: true, PaneId: -1 } && actual.AttemptId == plan.Id
                            && actual.BatchId == plan.BatchId && actual.PlanDigest == Store.Digest(plan), "successful submission did not persist its window-only plan identity");
                    else
                        Assert(actual == original, "failed submission replaced the original attachment reference");
                    var arguments = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(capture, plan.Id.ToString("N") + ".json")))!;
                    Assert(arguments.Contains("new-tab") && arguments.TakeLast(3).SequenceEqual(new[] { "pane", plan.Id.ToString("D"), "reattach" }), "fixture did not receive the actual reattach command");
                    Assert(!File.Exists(Store.ReceiptPath(plan.Id)), "reattach submission created a receipt");
                    var claim = Path.Combine(Path.GetDirectoryName(path)!, "claim");
                    if (outcome == "timeout")
                    {
                        Assert(failure!.Message.Contains("可能已经", StringComparison.Ordinal), "timeout hid the possibility of a late submission");
                        var deadline = System.Diagnostics.Stopwatch.StartNew();
                        while (!File.Exists(claim) && deadline.Elapsed < TimeSpan.FromSeconds(3)) Thread.Sleep(20);
                        Assert(File.Exists(claim), "late fixture did not finish after its release");
                    }
                    else if (outcome == "rejected") Assert(!File.Exists(claim), "rejected submission created a claim");
                    else Assert(File.Exists(claim), "successful fixture did not create the new Worker claim");
                    if (outcome == "success")
                    {
                        IOException? repeated = null;
                        try { Commands.SubmitReattachPane(Path.Combine(Store.Root, "must-not-start.exe"), plan); }
                        catch (IOException error) { repeated = error; }
                        Assert(repeated?.Message.Contains("已有窗格领取", StringComparison.Ordinal) == true, "an existing claim did not block repeated submission before process creation");
                        Assert(Store.Read<TerminalPaneReference>(path) == actual, "refused repeated submission changed the verified attachment");
                    }
                }
                finally
                {
                    Environment.SetEnvironmentVariable("AGENT_LAUNCHER_TERMINAL_FIXTURE", previousCapture);
                    Environment.SetEnvironmentVariable("AGENT_LAUNCHER_TERMINAL_FIXTURE_EXIT", previousExit);
                }
            });
        }
    }

    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
