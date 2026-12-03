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

        test("F06 a broken earlier Qoder wrapper cannot hide a usable installation", () =>
        {
            var first = Folder("shadow");
            var second = Folder("working");
            var bad = Path.Combine(first, "qoder.cmd");
            File.WriteAllText(bad, "@echo off\necho not a launcher\n");
            var good = Native(Path.Combine(second, "qoder.exe"));
            var previous = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", first + Path.PathSeparator + second);
                Check(Commands.DiscoverAgentInstalls("qoder", []).SequenceEqual([good]), "discovery reported the unusable wrapper or omitted the working installation");
                var resolved = Commands.Resolve("qoder", new() { Arguments = arguments });
                Check(resolved.Executable == good && resolved.Arguments.SequenceEqual(arguments), "automatic resolution stopped at the broken wrapper or changed argv");
                try { Commands.Resolve("qoder", new() { Executable = bad }); }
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

        test("F06 Pi's Windows installer launcher preserves the Node entry and arguments", () =>
        {
            var folder = Folder("pi-install");
            var bin = Folder("pi-node-on-path");
            var node = Native(Path.Combine(bin, "node.exe"));
            Native(Path.Combine(folder, "node.exe"));
            var entry = Path.Combine(folder, "pi-launcher.js");
            File.WriteAllText(entry, "// fixture");
            var wrapper = Path.Combine(folder, "pi.cmd");
            File.WriteAllText(wrapper, PiInstallerShim.Replace("\n", "\r\n"));
            var previous = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", bin);
                Check(Commands.DiscoverAgentInstalls("pi", [folder]).SequenceEqual([wrapper]), "Pi installer command was not usable in discovery");
                var command = Commands.Resolve("pi", new() { Executable = wrapper, Arguments = arguments });
                Check(command.Adapter == "node-shim" && command.Executable == node && command.Arguments.SequenceEqual([entry, .. arguments]), "Pi did not use its PATH-based Node entry");
                File.AppendAllText(wrapper, "\r\necho extra side effect\r\n");
                Check(Commands.DiscoverAgentInstalls("pi", [folder]).Count == 0, "a modified Pi wrapper was advertised as usable");
            }
            finally { Environment.SetEnvironmentVariable("PATH", previous); }
        });

        test("F06 standalone Cursor resolves the newest complete installed Node entry", () =>
        {
            var folder = Folder("cursor-install");
            var wrapper = Path.Combine(folder, "cursor-agent.cmd");
            File.WriteAllText(wrapper, CursorInstallerShim);
            string Entry(string version, bool hasEntry = true)
            {
                var directory = Directory.CreateDirectory(Path.Combine(folder, "versions", version)).FullName;
                Native(Path.Combine(directory, "node.exe"));
                var path = Path.Combine(directory, "index.js");
                if (hasEntry) File.WriteAllText(path, "// fixture");
                return path;
            }
            Entry("2026.2.7-ffff");
            Entry("2026.12.01-10-44-03-7777");
            var expected = Entry("2026.12.01-10-45-02-abcd");
            Entry("2026.12.2-ff00", hasEntry: false);
            Entry("2026.99.99-f00d");
            Entry("pending-launchers");
            var previous = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", folder);
                Check(Commands.DiscoverAgentInstalls("cursor", []).SequenceEqual([wrapper]), "standalone Cursor installer was not discoverable");
                var command = Commands.Resolve("cursor", new() { Arguments = arguments });
                Check(command.Adapter == "node-shim" && command.Executable == Path.Combine(Path.GetDirectoryName(expected)!, "node.exe")
                    && command.Arguments.SequenceEqual([expected, .. arguments]), "Cursor selected an older, invalid or incomplete version, or changed argv");
                File.AppendAllText(wrapper, "\necho extra side effect\n");
                Check(Commands.DiscoverAgentInstalls("cursor", []).Count == 0, "a modified Cursor wrapper was advertised as usable");
            }
            finally { Environment.SetEnvironmentVariable("PATH", previous); }
        });
    }

    private static void Check(bool condition, string failure)
    {
        if (!condition) throw new Exception(failure);
    }

    private const string PiInstallerShim = """
        @ECHO off
        SETLOCAL
        SET "node=node"
        "%node%" "%~dp0pi-launcher.js" %*
        SET "pi_exit_code=%ERRORLEVEL%"
        IF "%pi_exit_code%"=="9009" (
          IF "%node%"=="node" (
            "%SystemRoot%\System32\where.exe" /Q node
            IF ERRORLEVEL 1 GOTO node_missing
          ) ELSE IF NOT EXIST "%node%" GOTO node_missing
        )
        EXIT /B %pi_exit_code%
        :node_missing
        ECHO Pi could not find Node.js. Install Node.js 22.19.0 or newer, or rerun the installer at https://pi.dev. 1>&2
        EXIT /B %pi_exit_code%
        """;

    private const string CursorInstallerShim = """
        @echo off
        rem cursor-agent-promote-staged
        if exist "%~dp0versions\promote-staged.cmd" call "%~dp0versions\promote-staged.cmd"
        if errorlevel 1 exit /b 1
        @echo off
        setlocal enabledelayedexpansion
        set "CURSOR_INVOKED_AS=%~nx0"

        REM Get the directory of this script
        set "SCRIPT_DIR=%~dp0"
        REM Remove trailing backslash
        if "%SCRIPT_DIR:~-1%"=="\" set "SCRIPT_DIR=%SCRIPT_DIR:~0,-1%"

        %SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%\cursor-agent.ps1" %*
        """;
}
