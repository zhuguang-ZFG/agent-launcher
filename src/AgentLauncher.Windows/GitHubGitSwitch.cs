using System.Diagnostics;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

internal sealed record GitHubGitResult(int ExitCode, string Output = "");

public static partial class GitHubIntegrationService
{
    public static Task<GitHubAccountStoreState> SwitchActiveGitAccountAsync(GitHubAccountRecord account,
        bool updateGlobalGitConfig, string? dataDir = null, CancellationToken ct = default) =>
        Task.Run(() => SwitchActiveGitAccountCore(account, updateGlobalGitConfig, dataDir,
            (arguments, input) => ExecuteGit(arguments, input, ct)), ct);

    public static GitHubAccountStoreState SwitchActiveGitAccount(GitHubAccountRecord account, bool updateGlobalGitConfig, string? dataDir = null) =>
        SwitchActiveGitAccountCore(account, updateGlobalGitConfig, dataDir, (arguments, input) => ExecuteGit(arguments, input));

    internal static (string Name, string Email) CommitIdentity(GitHubAccountRecord account)
    {
        var login = account.Login.Trim();
        if (login.Length is < 1 or > 39 || login.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '-'))
            throw new InvalidDataException("GitHub 登录名无效，请重新验证账号。");
        var name = string.IsNullOrWhiteSpace(account.DisplayName) ? login : account.DisplayName.Trim();
        var email = account.Email.Trim();
        if (email.Length == 0)
        {
            if (account.GitHubUserId is not > 0) throw new InvalidDataException("账号未公开邮箱且缺少 GitHub 用户编号，请重新验证账号以生成正确的 noreply 提交邮箱。");
            email = $"{account.GitHubUserId}+{login}@users.noreply.github.com";
        }
        if (name.Any(char.IsControl) || name.Length > 256 || email.Length > 320 || email.Any(char.IsWhiteSpace) || email.Any(char.IsControl) || email.Count(ch => ch == '@') != 1)
            throw new InvalidDataException("Git 提交身份无效，请检查账号姓名与邮箱。");
        return (name, email);
    }

    internal static GitHubAccountStoreState SwitchActiveGitAccountCore(GitHubAccountRecord account, bool updateGlobalGitConfig,
        string? dataDir, Func<string[], string?, GitHubGitResult> run)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.Id == Guid.Empty) throw new InvalidDataException("GitHub 账号标识无效。");
        const string mutexName = "Local\\AgentLauncher.GitHubSwitch";
        using var mutex = new Mutex(false, mutexName);
        var held = false;
        try
        {
            try { held = mutex.WaitOne(TimeSpan.FromSeconds(10)); } catch (AbandonedMutexException) { held = true; }
            if (!held) throw new IOException("另一个 GitHub 账号切换正在执行，请稍后重试。");
            var original = LoadState(dataDir);
            var updated = new GitHubAccountStoreState { ActiveAccountId = account.Id,
                Accounts = original.Accounts.Where(item => item.Id != account.Id).Select(item => item with { IsActive = false }).ToList() };
            updated.Accounts.Add(account with { IsActive = true });
            if (!updateGlobalGitConfig) { SaveState(updated, dataDir); return updated; }

            var (name, email) = CommitIdentity(account);
            var token = UnprotectToken(account.EncryptedToken);
            ValidateCredentialValue(token);
            var login = account.Login.Trim();
            var keys = new[] { "user.name", "user.email", "credential.https://github.com.username", "credential.helper" };
            var baseline = keys.ToDictionary(key => key, key => ReadGlobalValues(run, key), StringComparer.Ordinal);
            // Snapshot only the selected username's existing helper entry. Another saved account's
            // token is not proof that a helper held that credential before this transaction.
            var priorCredential = run(["credential", "fill"], CredentialInput(login, null));
            var priorPassword = priorCredential.ExitCode == 0 ? CredentialPassword(priorCredential.Output, login) : null;
            var changed = new List<string>();
            var credentialAttempted = false;
            try
            {
                void Write(string key, string value)
                {
                    changed.Add(key);
                    RequireGit(run(["config", "--global", "--replace-all", key, value], null), "更新 Git 配置");
                }
                if (baseline["credential.helper"].Length == 0 || baseline["credential.helper"].All(string.IsNullOrWhiteSpace))
                    Write("credential.helper", "manager");
                Write("credential.https://github.com.username", login);
                credentialAttempted = true;
                RequireGit(run(["credential", "approve"], CredentialInput(login, token)), "保存 GitHub HTTPS 凭据");
                var filled = RequireGit(run(["credential", "fill"], "protocol=https\nhost=github.com\n\n"), "验证 GitHub HTTPS 凭据");
                if (!CredentialMatches(filled, login, token)) throw new IOException("Git 凭据助手未返回所选账号的凭据，切换未完成；请检查凭据助手配置。");
                Write("user.name", name);
                Write("user.email", email);
                if (!ReadGlobalValues(run, "user.name").SequenceEqual([name]) || !ReadGlobalValues(run, "user.email").SequenceEqual([email]))
                    throw new IOException("Git 提交身份回读不一致，切换未完成。");
                SaveState(updated, dataDir);
                return updated;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                var rollbackFailed = false;
                if (credentialAttempted)
                {
                    try
                    {
                        RequireGit(run(["credential", "reject"], CredentialInput(login, null)), "撤销未完成凭据");
                        if (priorPassword is not null)
                            RequireGit(run(["credential", "approve"], CredentialInput(login, priorPassword)), "恢复原账号凭据");
                    }
                    catch (Exception rollbackError) when (rollbackError is not OutOfMemoryException) { rollbackFailed = true; }
                }
                foreach (var key in changed.AsEnumerable().Reverse())
                {
                    try
                    {
                        var clear = run(["config", "--global", "--unset-all", key], null);
                        if (clear.ExitCode is not (0 or 5)) RequireGit(clear, "恢复 Git 配置");
                        foreach (var value in baseline[key]) RequireGit(run(["config", "--global", "--add", key, value], null), "恢复 Git 配置");
                    }
                    catch (Exception rollbackError) when (rollbackError is not OutOfMemoryException) { rollbackFailed = true; }
                }
                throw new IOException(rollbackFailed
                    ? "GitHub 账号切换失败，未保存新活动账号；部分 Git 配置或凭据未能恢复，请检查 Git 全局配置及凭据管理器后重试。"
                    : "GitHub 账号切换失败，未保存新活动账号，已恢复原提交配置；请检查 Git 凭据助手与账号令牌后重试。", error);
            }
        }
        finally { if (held) mutex.ReleaseMutex(); }
    }

    private static string[] ReadGlobalValues(Func<string[], string?, GitHubGitResult> run, string key)
    {
        var result = run(["config", "--global", "--get-all", key], null);
        if (result.ExitCode == 1) return [];
        return RequireGit(result, "读取 Git 全局配置").TrimEnd('\r', '\n').Split('\n').Select(value => value.TrimEnd('\r')).ToArray();
    }

    private static string RequireGit(GitHubGitResult result, string action) => result.ExitCode == 0 ? result.Output
        : throw new IOException($"{action}失败（git 退出码 {result.ExitCode}）。");

    private static void ValidateCredentialValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 8192 || value.Any(char.IsControl))
            throw new InvalidDataException("GitHub 凭据无效，请重新验证令牌。");
    }

    private static string CredentialInput(string login, string? token) =>
        $"protocol=https\nhost=github.com\nusername={login}\n" + (token is null ? "" : $"password={token}\n") + "\n";

    private static bool CredentialMatches(string output, string login, string token)
        => CredentialPassword(output, login) == token;

    private static string? CredentialPassword(string output, string login)
    {
        var lines = output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Count(line => line.StartsWith("username=", StringComparison.Ordinal)) != 1
            || lines.Count(line => line.StartsWith("password=", StringComparison.Ordinal)) != 1
            || !lines.Contains("username=" + login, StringComparer.Ordinal)) return null;
        var password = lines.Single(line => line.StartsWith("password=", StringComparison.Ordinal))[9..];
        ValidateCredentialValue(password);
        return password;
    }

    private static GitHubGitResult ExecuteGit(string[] arguments, string? input, CancellationToken ct = default)
    {
        var start = new ProcessStartInfo(ResolveGitExe()) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "never";
        using var process = Process.Start(start) ?? throw new IOException("无法启动 git.exe。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            if (input is not null) process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token).GetAwaiter().GetResult();
            process.StandardInput.Close();
            process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            var captured = output.GetAwaiter().GetResult();
            _ = error.GetAwaiter().GetResult(); // Never expose helper output: it may contain credentials.
            return new GitHubGitResult(process.ExitCode, captured);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
            throw new IOException("Git 操作已取消或超过 10 秒，已终止子进程。");
        }
    }
}
