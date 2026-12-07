using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class TestIsolation
{
    public static void Require()
    {
#if !INTEGRATION_TESTS
        throw new InvalidOperationException("Stateful tests require an INTEGRATION_TESTS build. No state was accessed.");
#else
        var requested=Environment.GetEnvironmentVariable("AGENT_LAUNCHER_TEST_ROOT");
        if(string.IsNullOrWhiteSpace(requested)||!Path.IsPathFullyQualified(requested))throw new InvalidOperationException("Stateful tests require an explicit absolute test root.");
        var expected=Path.TrimEndingDirectorySeparator(Path.GetFullPath(requested));
        if(!Path.GetFileName(expected).StartsWith("AgentLauncher-tests-",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Test root directory must start with AgentLauncher-tests-.");
        if(!string.Equals(expected,Path.TrimEndingDirectorySeparator(Store.Root),StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Referenced Windows assembly ignored the test root; stateful tests refused.");
        var production=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"AgentLauncher");
        if(expected.StartsWith(production+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||string.Equals(expected,production,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Tests may not run inside production state.");
        RequirePlainLocalPath(expected);
        var physicalExpected=CanonicalPath(expected);var physicalProduction=CanonicalPath(production);
        if(physicalExpected.StartsWith(physicalProduction+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||string.Equals(physicalExpected,physicalProduction,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Tests may not reach production state through a path alias.");
#endif
    }

    public static void RequireWritablePath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException("Diagnostic destinations must be absolute paths.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.TrimEndingDirectorySeparator(Store.Root);
        if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
            && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Diagnostic destinations must be inside the isolated test root.");
        RequirePlainLocalPath(full);
    }

    private static void RequirePlainLocalPath(string full)
    {
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.IndexOf(':', 2) >= 0)
            throw new InvalidOperationException("Test paths must be regular local paths, not device paths or streams.");
        for (var current = new DirectoryInfo(full); current is not null; current = current.Parent)
        {
            try
            {
                if ((File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Test paths cannot traverse reparse points.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static string CanonicalPath(string path)
    {
        var suffix=new Stack<string>();var existing=new DirectoryInfo(path);
        while(!existing.Exists)
        {
            suffix.Push(existing.Name);
            existing=existing.Parent??throw new InvalidOperationException("Test root has no existing local ancestor.");
        }
        var resolved=PhysicalDirectory.Resolve(existing.FullName).Path;
        foreach(var segment in suffix)resolved=Path.Combine(resolved,segment);
        return Path.TrimEndingDirectorySeparator(resolved);
    }
}
