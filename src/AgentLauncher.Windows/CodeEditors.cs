using System.Diagnostics;

namespace AgentLauncher.Windows;

public sealed record CodeEditorCandidate(string Id, string Name, string Executable, bool SupportsGotoFlag);

public sealed record WorkspaceChangeList(bool Ok, string Branch, string[] Entries, string Error)
{
    public static WorkspaceChangeList Fail(string error) => new(false, "", [], error);
}

public static class CodeEditors
{
    private static readonly (string Id, string Name, string CliName, string GuiExeName, string ProgramSubdir, bool SupportsGoto)[] KnownEditors =
    [
        ("cursor", "Cursor", "cursor", "Cursor.exe", "cursor", true),
        ("vscode", "VS Code", "code", "Code.exe", "Microsoft VS Code", true),
        ("windsurf", "Windsurf", "windsurf", "Windsurf.exe", "Windsurf", true),
        ("qoder", "Qoder", "qoder", "Qoder.exe", "Qoder", true),
        ("trae", "Trae", "trae", "Trae.exe", "Trae", false)
    ];

    private static readonly HashSet<string> DangerousExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".jse", ".wsf", ".wsh",
        ".msi", ".msp", ".scr", ".pif", ".hta", ".reg", ".lnk", ".url", ".cpl", ".dll"
    };

    public static bool IsDangerousExecutablePath(string? path)
    {
        return !string.IsNullOrWhiteSpace(path) && DangerousExtensions.Contains(Path.GetExtension(path));
    }

    public static IReadOnlyList<CodeEditorCandidate> Discover(IReadOnlyList<string>? searchDirs = null, bool includeDefaultLocations = true)
    {
        var dirs = searchDirs ?? Commands.InstallSearchDirs();
        var results = new List<CodeEditorCandidate>();
        var localPrograms = includeDefaultLocations
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
            : null;
        var programFiles = includeDefaultLocations ? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) : null;

        foreach (var spec in KnownEditors)
        {
            string? resolvedExe = null;
            if (localPrograms is not null)
            {
                var candidate = Path.Combine(localPrograms, spec.ProgramSubdir, spec.GuiExeName);
                if (File.Exists(candidate)) resolvedExe = candidate;
            }
            if (resolvedExe is null && programFiles is not null)
            {
                var candidate = Path.Combine(programFiles, spec.ProgramSubdir, spec.GuiExeName);
                if (File.Exists(candidate)) resolvedExe = candidate;
            }
            if (resolvedExe is null)
            {
                var candidates = includeDefaultLocations
                    ? Commands.DiscoverInstalls(spec.CliName, dirs)
                    : ScanDirectoriesOnly(spec.CliName, dirs);
                foreach (var hit in candidates)
                {
                    resolvedExe = ResolveGuiExe(hit, spec.GuiExeName);
                    if (resolvedExe is not null) break;
                }
            }
            if (resolvedExe is not null)
                results.Add(new CodeEditorCandidate(spec.Id, spec.Name, resolvedExe, spec.SupportsGoto));
        }
        return results;
    }

    private static IEnumerable<string> ScanDirectoriesOnly(string cliName, IReadOnlyList<string> dirs)
    {
        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathFullyQualified(dir)) continue;
            foreach (var ext in new[] { ".exe", ".cmd" })
            {
                var candidate = Path.Combine(dir, cliName + ext);
                if (File.Exists(candidate)) yield return candidate;
            }
        }
    }

    private static string? ResolveGuiExe(string cliPath, string guiExeName)
    {
        if (cliPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return cliPath;
        // Standard Electron installations ship a CLI wrapper in bin or resources\app\bin.
        var bin = Directory.GetParent(cliPath);
        if (bin is null || !bin.Name.Equals("bin", StringComparison.OrdinalIgnoreCase)) return null;
        var install = bin.Parent;
        if (install is { Parent: { } resources } && install.Name.Equals("app", StringComparison.OrdinalIgnoreCase)
            && resources.Name.Equals("resources", StringComparison.OrdinalIgnoreCase))
            install = resources.Parent;
        if (install is null) return null;
        var executable = Path.Combine(install.FullName, guiExeName);
        return File.Exists(executable) ? executable : null;
    }

    public static string[] BuildOpenArguments(CodeEditorCandidate editor, string targetPath, int? line = null, int? column = null)
    {
        ArgumentNullException.ThrowIfNull(editor);
        var full = Path.GetFullPath(targetPath);
        if (editor.SupportsGotoFlag && line is > 0 && !Directory.Exists(full))
        {
            var location = column is > 0 ? $"{full}:{line.Value}:{column.Value}" : $"{full}:{line.Value}";
            return ["--goto", location];
        }
        return [full];
    }

    public static void LaunchEditorOrReveal(string targetPath, int? line = null, int? column = null, CodeEditorCandidate? preferredEditor = null)
    {
        var start = CreateOpenStartInfo(targetPath, line, column, () => preferredEditor ?? Discover().FirstOrDefault());
        Process.Start(start)?.Dispose();
    }

    internal static ProcessStartInfo CreateOpenStartInfo(string targetPath, int? line, int? column, Func<CodeEditorCandidate?> detectEditor)
    {
        var full = Path.GetFullPath(targetPath);
        var isDirectory = Directory.Exists(full);
        if (!isDirectory)
        {
            if (!File.Exists(full)) throw new IOException("目标文件不存在：" + full);
            if (IsDangerousExecutablePath(full)) return ExplorerStartInfo(full, select: true);
        }

        var editor = detectEditor();
        if (editor is null || !Path.IsPathFullyQualified(editor.Executable)
            || !editor.Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(editor.Executable))
            return ExplorerStartInfo(full, select: !isDirectory);

        var start = new ProcessStartInfo(editor.Executable) { UseShellExecute = false };
        foreach (var arg in BuildOpenArguments(editor, full, isDirectory ? null : line, column))
            start.ArgumentList.Add(arg);
        return start;
    }

    public static void OpenDirectoryInExplorer(string directory)
    {
        var full = Path.GetFullPath(directory);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("工作目录不存在或无法访问：" + full);
        Process.Start(ExplorerStartInfo(full, select: false))?.Dispose();
    }

    private static ProcessStartInfo ExplorerStartInfo(string fullPath, bool select)
    {
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var start = new ProcessStartInfo(explorer) { UseShellExecute = false };
        // Explorer parses commas as switches. Quote the existing file system path even when it has no spaces.
        start.Arguments = select ? $"/select,\"{fullPath}\"" : $"\"{fullPath}\"";
        return start;
    }

    public static string FormatGitPaneBadge(WorkspaceChangeList changes)
    {
        if (!changes.Ok || string.IsNullOrWhiteSpace(changes.Branch)) return "";
        var branch = changes.Branch.Trim();
        var dots = branch.IndexOf("...", StringComparison.Ordinal);
        if (dots > 0) branch = branch[..dots];
        var bracket = branch.IndexOf(" [", StringComparison.Ordinal);
        if (bracket > 0) branch = branch[..bracket];
        const string unborn = "No commits yet on ";
        if (branch.StartsWith(unborn, StringComparison.Ordinal)) branch = branch[unborn.Length..];
        else if (branch == "HEAD (no branch)") branch = "detached";
        if (branch.Length > 28) branch = branch[..27] + "…";
        var count = changes.Entries.Length;
        return count > 0 ? $"{branch} · {count} 项改动" : branch;
    }
}
