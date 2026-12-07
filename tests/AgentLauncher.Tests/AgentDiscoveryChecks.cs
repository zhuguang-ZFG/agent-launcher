using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class AgentDiscoveryChecks
{
    public static void Run(Action<string, Action> test, string temp)
    {
        var root = Path.Combine(temp, "agent-discovery");
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        string Native(string path) { File.Copy(Environment.ProcessPath!, path); return path; }
        var arguments = new[] { "", "中文 & literal", "quote\" and space" };

        test("F06 a broken earlier Node wrapper cannot hide a usable installation", () =>
        {
            var first = Folder("shadow");
            var second = Folder("working");
            var bad = Path.Combine(first, "chipdeck.cmd");
            File.WriteAllText(bad, "@echo off\necho not a launcher\n");
            var good = Native(Path.Combine(second, "chipdeck.exe"));
            var previous = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", first + Path.PathSeparator + second);
                Check(Commands.DiscoverAgentInstalls("chipdeck", []).SequenceEqual([good]), "discovery reported the unusable wrapper or omitted the working installation");
                var resolved = Commands.Resolve("chipdeck", new() { Arguments = arguments });
                Check(resolved.Executable == good && resolved.Arguments.SequenceEqual(arguments), "automatic resolution stopped at the broken wrapper or changed argv");
                try { Commands.Resolve("chipdeck", new() { Executable = bad }); }
                catch (IOException error) when (error.Message.Contains("脚本适配未识别", StringComparison.Ordinal)) { return; }
                throw new Exception("an explicit invalid wrapper silently fell back to a different executable");
            }
            finally { Environment.SetEnvironmentVariable("PATH", previous); }
        });

        test("F06 discovery distinguishes absent and incomplete installs without hiding a usable alternative", () =>
        {
            var folder = Folder("diagnostics");
            var missing = CustomAgentTemplate.Create("Missing fixture", Path.Combine(folder, "missing.exe"));
            var wrapper = Path.Combine(folder, "incomplete.cmd");
            File.WriteAllText(wrapper, "@echo off\n\"%~dp0target.exe\" %*\n");
            var incomplete = CustomAgentTemplate.Create("Incomplete fixture", wrapper);
            var absentResult = Commands.InspectAgentInstalls(missing.Id, [], [missing]);
            var incompleteResult = Commands.InspectAgentInstalls(incomplete.Id, [], [incomplete]);
            Check(absentResult.UsablePaths.Count == 0 && absentResult.Rejection is null, "a missing launcher was reported as rejected");
            Check(incompleteResult.UsablePaths.Count == 0 && incompleteResult.Rejection?.Contains("原生程序不存在", StringComparison.Ordinal) == true,
                "discovery lost the reason an installed launcher was unusable");
            Native(Path.Combine(folder, "target.exe"));
            var repaired = Commands.InspectAgentInstalls(incomplete.Id, [], [incomplete]);
            Check(repaired.UsablePaths.SequenceEqual([wrapper]) && repaired.Rejection is null, "discovery kept the rejection after repairing the install");
        });

    }

    private static void Check(bool condition, string failure)
    {
        if (!condition) throw new Exception(failure);
    }
}
