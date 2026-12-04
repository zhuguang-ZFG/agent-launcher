using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class GitHubIntegrationChecks
{
    public static void Run(Action<string, Action> test, Action<bool, string> assert)
    {
        test("F15 GitHub hidden email uses numeric user id and rejects legacy unknown fallback", () =>
        {
            var account = Account("test-user", "next-token");
            account.Email = "";
            account.GitHubUserId = 123456;
            assert(GitHubIntegrationService.CommitIdentity(account).Email == "123456+test-user@users.noreply.github.com", "Incorrect GitHub noreply format");
            account.GitHubUserId = null;
            Reject(() => GitHubIntegrationService.CommitIdentity(account), assert);
        });

        test("F15 GitHub switch verifies credential consumer and commits active identity only after success", () => Isolated(root =>
        {
            var original = Account("previous-user", "previous-token");
            var selected = Account("selected-user", "selected-token");
            GitHubIntegrationService.SaveState(new() { Accounts = [original, selected], ActiveAccountId = original.Id }, root);
            var git = new FakeGit();
            var result = GitHubIntegrationService.SwitchActiveGitAccountCore(selected, true, root, git.Run);
            assert(result.ActiveAccountId == selected.Id && result.Accounts.Single(item => item.Id == selected.Id).IsActive, "Selected account was not activated");
            assert(git.Configuration["user.name"].Single() == selected.DisplayName && git.Configuration["user.email"].Single() == selected.Email, "Git author identity differs from account");
            assert(git.Configuration["credential.https://github.com.username"].Single() == selected.Login, "Git authentication selector differs from account");
            assert(git.Credential == "username=selected-user\npassword=selected-token\n", "Credential was not supplied through stdin");
            assert(git.Arguments.All(args => !args.Any(arg => arg.Contains("selected-token", StringComparison.Ordinal))), "Token leaked to git argv");
        }));

        test("F15 GitHub helper failure ignored approval and config failure preserve active account and roll back identity", () =>
        {
            foreach (var fault in new[] { "approve", "fill", "wrong-account", "email", "timeout" }) Isolated(root =>
            {
                var original = Account("previous-user", "previous-token");
                original.IsActive = true;
                var selected = Account("selected-user", "selected-token");
                GitHubIntegrationService.SaveState(new() { Accounts = [original, selected], ActiveAccountId = original.Id }, root);
                var before = File.ReadAllBytes(Path.Combine(root, "github-accounts.json"));
                var git = new FakeGit { Fault = fault };
                var failed = false;
                try { GitHubIntegrationService.SwitchActiveGitAccountCore(selected, true, root, git.Run); }
                catch (IOException error) { failed = true; assert(!error.Message.Contains("selected-token", StringComparison.Ordinal), "Error leaked token"); }
                assert(failed, "Git failure was reported as success: " + fault);
                assert(File.ReadAllBytes(Path.Combine(root, "github-accounts.json")).SequenceEqual(before), "Failed switch changed active state");
                assert(git.Configuration["user.name"].SequenceEqual(["Previous Name"]) && git.Configuration["user.email"].SequenceEqual(["previous@example.invalid"]), "Failed switch changed commit identity");
                assert(!git.Configuration.ContainsKey("credential.https://github.com.username"), "Failed switch retained credential selector");
                assert(!selected.IsActive, "Failed switch mutated caller account");
            });
        });
        test("DPAPI token ProtectToken and UnprotectToken roundtrip", () =>
        {
            const string sampleToken = "ghp_ExampleToken1234567890abcdef";
            var protectedValue = GitHubIntegrationService.ProtectToken(sampleToken);
            assert(protectedValue.StartsWith("v1:", StringComparison.Ordinal), "protected token should have v1: prefix");
            assert(!protectedValue.Contains(sampleToken, StringComparison.Ordinal), "protected token must not contain plaintext");

            var unprotected = GitHubIntegrationService.UnprotectToken(protectedValue);
            assert(unprotected == sampleToken, "unprotected token should match original plaintext");

            var invalidRejected = false;
            try
            {
                _ = GitHubIntegrationService.UnprotectToken("invalid-payload");
            }
            catch (InvalidDataException)
            {
                invalidRejected = true;
            }
            assert(invalidRejected, "invalid token payload should throw InvalidDataException");
        });

        test("Multi-account store save, load, and switch active account in isolated temp dir", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-github-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var empty = GitHubIntegrationService.LoadState(tempDir);
                assert(empty.Accounts.Count == 0, "fresh temp dir should load empty accounts");
                assert(empty.ActiveAccountId is null, "fresh temp dir should have null ActiveAccountId");

                var acc1 = new GitHubAccountRecord
                {
                    Id = Guid.NewGuid(),
                    Label = "Work",
                    Login = "work-user",
                    DisplayName = "Work User",
                    Email = "work@example.com",
                    EncryptedToken = GitHubIntegrationService.ProtectToken("ghp_work_token_1"),
                    IsActive = true
                };
                var acc2 = new GitHubAccountRecord
                {
                    Id = Guid.NewGuid(),
                    Label = "Personal",
                    Login = "personal-user",
                    DisplayName = "Personal User",
                    Email = "personal@example.com",
                    EncryptedToken = GitHubIntegrationService.ProtectToken("ghp_personal_token_2"),
                    IsActive = false
                };

                var initialState = new GitHubAccountStoreState
                {
                    Accounts = [acc1, acc2],
                    ActiveAccountId = acc1.Id
                };
                GitHubIntegrationService.SaveState(initialState, tempDir);

                var loaded = GitHubIntegrationService.LoadState(tempDir);
                assert(loaded.Accounts.Count == 2, $"expected 2 accounts, got {loaded.Accounts.Count}");
                assert(loaded.ActiveAccountId == acc1.Id, "expected acc1 to be active initially");
                assert(GitHubIntegrationService.UnprotectToken(loaded.Accounts[0].EncryptedToken) == "ghp_work_token_1", "acc1 token roundtrip failed");

                var switched = GitHubIntegrationService.SwitchActiveGitAccount(acc2, updateGlobalGitConfig: false, dataDir: tempDir);
                assert(switched.ActiveAccountId == acc2.Id, "switched state ActiveAccountId should be acc2");

                var reloaded = GitHubIntegrationService.LoadState(tempDir);
                assert(reloaded.ActiveAccountId == acc2.Id, "reloaded ActiveAccountId should be acc2");
                assert(reloaded.Accounts.Single(a => a.Id == acc1.Id).IsActive == false, "acc1 should be inactive after switch");
                assert(reloaded.Accounts.Single(a => a.Id == acc2.Id).IsActive == true, "acc2 should be active after switch");
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        });
    }

    private static GitHubAccountRecord Account(string login, string token) => new()
    {
        Login = login, DisplayName = login + " Name", Email = login + "@example.invalid", EncryptedToken = GitHubIntegrationService.ProtectToken(token)
    };

    private static void Isolated(Action<string> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-github-switch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { action(root); }
        finally { Directory.Delete(root, true); }
    }

    private static void Reject(Action action, Action<bool, string> assert)
    {
        var rejected = false;
        try { action(); } catch (InvalidDataException) { rejected = true; }
        assert(rejected, "Invalid account identity was accepted");
    }

    private sealed class FakeGit
    {
        internal Dictionary<string, List<string>> Configuration { get; } = new(StringComparer.Ordinal)
        {
            ["user.name"] = ["Previous Name"], ["user.email"] = ["previous@example.invalid"], ["credential.helper"] = ["fixture-helper"]
        };
        internal List<string[]> Arguments { get; } = [];
        internal string Credential { get; private set; } = "";
        internal string Fault { get; init; } = "";

        internal GitHubGitResult Run(string[] arguments, string? input)
        {
            Arguments.Add(arguments);
            if (arguments is ["config", "--global", var action, var key, ..])
            {
                if (action == "--get-all") return Configuration.TryGetValue(key, out var values) ? new(0, string.Join('\n', values) + "\n") : new(1);
                if (action == "--unset-all") return new(Configuration.Remove(key) ? 0 : 5);
                if (action == "--replace-all")
                {
                    if (Fault == "email" && key == "user.email") return new(128);
                    Configuration[key] = [arguments[4]];
                    return new(0);
                }
                if (action == "--add")
                {
                    if (!Configuration.TryGetValue(key, out var appendValues)) Configuration[key] = appendValues = [];
                    appendValues.Add(arguments[4]); return new(0);
                }
            }
            if (arguments is ["credential", "approve"])
            {
                if (Fault == "timeout") throw new IOException("fixture timeout");
                if (Fault == "approve") return new(1);
                Credential = string.Join('\n', input!.Split('\n').Where(line => line.StartsWith("username=", StringComparison.Ordinal) || line.StartsWith("password=", StringComparison.Ordinal))) + "\n";
                return new(0);
            }
            if (arguments is ["credential", "fill"])
                return Fault == "fill" ? new(128) : new(0, Fault == "wrong-account" ? "username=previous-user\npassword=previous-token\n" : Credential);
            if (arguments is ["credential", "reject"]) { Credential = ""; return new(0); }
            throw new InvalidOperationException("Unexpected fake git command: " + string.Join(' ', arguments));
        }
    }
}
