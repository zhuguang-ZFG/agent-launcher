using System.Globalization;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static partial class Commands
{
    // Match the installer launchers as data. Do not run their shell, diagnostics, or update steps.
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

    private static readonly string[] CursorVersionFormats = ["yyyy.M.d", "yyyy.M.d-HH-mm-ss"];

    private static CommandSpec? ResolveInstallerShim(string agentId, string text, string folder, string[] arguments)
    {
        if (agentId == "pi" && text == PiInstallerShim.Replace("\r\n", "\n"))
        {
            var entry = Path.Combine(folder, "pi-launcher.js");
            if (!File.Exists(entry)) throw new FileNotFoundException("Pi 的入口脚本不存在，请修复 Pi 安装。");
            var node = FindExe("node.exe") ?? throw new FileNotFoundException("未找到 Node.js，请先安装 Pi 所需的 Node.js。");
            return new(node, [entry, .. arguments], "node-shim");
        }

        if (agentId != "cursor" || text != CursorInstallerShim.Replace("\r\n", "\n")) return null;
        var instance = File.Exists(Path.Combine(folder, "node.exe")) && File.Exists(Path.Combine(folder, "index.js"))
            ? folder : FindCursorVersion(Path.Combine(folder, "versions"));
        if (instance is null) throw new FileNotFoundException("未找到完整的 Cursor CLI 安装（需要 node.exe 和 index.js）。");
        return new(Path.Combine(instance, "node.exe"), [Path.Combine(instance, "index.js"), .. arguments], "node-shim");
    }

    private static string? FindCursorVersion(string versions)
    {
        if (!Directory.Exists(versions)) return null;
        string? selected = null;
        DateTime newest = default;
        foreach (var directory in Directory.EnumerateDirectories(versions))
        {
            var name = Path.GetFileName(directory);
            var separator = name.LastIndexOf('-');
            if (separator < 0 || !IsCursorCommit(name.AsSpan(separator + 1))) continue;
            if (!DateTime.TryParseExact(name.AsSpan(0, separator), CursorVersionFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var version)) continue;
            if (selected is not null && (version < newest || version == newest && string.CompareOrdinal(directory, selected) <= 0)) continue;
            if (!File.Exists(Path.Combine(directory, "node.exe")) || !File.Exists(Path.Combine(directory, "index.js"))) continue;
            selected = directory;
            newest = version;
        }
        return selected;
    }

    private static bool IsCursorCommit(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) return false;
        foreach (var c in value)
            if (c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) return false;
        return true;
    }
}
