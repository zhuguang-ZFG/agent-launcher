using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ApplicationDataDirectoryChecks
{
    internal static void Run(Action<string, Action> test)
    {
        test("R17 selected data directory is explicit and inherited without weakening test isolation", () =>
        {
            var previous = Environment.GetEnvironmentVariable(ApplicationDataDirectory.EnvironmentName);
            try
            {
                var destination = Path.Combine(Store.Root, "separate-workspace");
                var rest = ApplicationDataDirectory.ConfigureFromArguments(["--data-directory", destination, "--security-center"]);
                if (!rest.SequenceEqual(["--security-center"]) || Environment.GetEnvironmentVariable(ApplicationDataDirectory.EnvironmentName) != ApplicationDataDirectory.Resolve(destination))
                    throw new InvalidOperationException("Workspace argument or inherited directory lost.");
                TestIsolation.Require();
                if (ApplicationDataDirectory.Resolve(destination.ToUpperInvariant()) != ApplicationDataDirectory.Resolve(destination.ToLowerInvariant()))
                    throw new InvalidOperationException("Case aliases create different workspace scopes.");
                foreach (var path in new[] { "relative", @"C:\", @"\\server\share", @"\\?\C:\workspace" })
                {
                    try { ApplicationDataDirectory.Resolve(path); }
                    catch (InvalidDataException) { continue; }
                    throw new InvalidOperationException("Ambiguous or non-local directory accepted.");
                }
                foreach (var args in new[] { new[] { "--data-directory" }, new[] { "--data-directory", destination, "--data-directory", destination } })
                {
                    try { ApplicationDataDirectory.ConfigureFromArguments(args); }
                    catch (InvalidDataException) { continue; }
                    throw new InvalidOperationException("Ambiguous directory arguments accepted.");
                }
            }
            finally { Environment.SetEnvironmentVariable(ApplicationDataDirectory.EnvironmentName, previous); }
        });
        test("R17 junction aliases use the same data directory and retain default identity", () =>
        {
            var physical = Path.Combine(Store.Root, "data-physical"); Directory.CreateDirectory(physical);
            var link = Path.Combine(Store.Root, "data-junction");
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, physical }) start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)!; process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException("Cannot create junction fixture.");
            try
            {
                if (ApplicationDataDirectory.Resolve(Path.Combine(link, "new-child")) != ApplicationDataDirectory.Resolve(Path.Combine(physical, "new-child")))
                    throw new InvalidOperationException("Junction aliases create different workspace scopes.");
                var legacy = ApplicationDataDirectory.Resolve(null);
                if (ApplicationDataDirectory.Resolve(legacy.ToUpperInvariant()) != legacy) throw new InvalidOperationException("Default IPC identity changed.");
            }
            finally { Directory.Delete(link); }
        });
    }
}
