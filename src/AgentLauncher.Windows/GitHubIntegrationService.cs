using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static partial class GitHubIntegrationService
{
    private const string StoreFileName = "github-accounts.json";
    private const string UserAgentHeader = "AgentLauncher/1.0";
    private const string TokenPrefix = "v1:";
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("AgentLauncher.GitHub.v1");
    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgentHeader);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static GitHubAccountStoreState LoadState(string? dataDir = null)
    {
        var path = GetStorePath(dataDir);
        var state = Store.Read<GitHubAccountStoreState>(path) ?? new GitHubAccountStoreState();
        state.Accounts ??= [];
        return state;
    }

    public static void SaveState(GitHubAccountStoreState state, string? dataDir = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.Accounts ??= [];
        var path = GetStorePath(dataDir);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Store.Save(path, state);
    }

    public static string ProtectToken(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        var bytes = Encoding.UTF8.GetBytes(token);
        try
        {
            if (bytes.Length is 0 or > 16384)
                throw new InvalidDataException("GitHub token is empty or exceeds the maximum supported length.");

            var encrypted = TransformDpapi(bytes, decrypt: false);
            try
            {
                return TokenPrefix + Convert.ToBase64String(encrypted);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(encrypted);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static string UnprotectToken(string encryptedToken)
    {
        if (string.IsNullOrEmpty(encryptedToken) || !encryptedToken.StartsWith(TokenPrefix, StringComparison.Ordinal) || encryptedToken.Length > 32768)
            throw new InvalidDataException("Protected GitHub token format is invalid.");

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(encryptedToken[TokenPrefix.Length..]);
        }
        catch (FormatException)
        {
            throw new InvalidDataException("Protected GitHub token payload is not valid Base64.");
        }

        try
        {
            var plain = TransformDpapi(bytes, decrypt: true);
            try
            {
                if (plain.Length is 0 or > 16384)
                    throw new InvalidDataException("Decrypted GitHub token size is invalid.");

                return new UTF8Encoding(false, true).GetString(plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static async Task<GitHubAccountRecord> VerifyTokenAndFetchUserAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("GitHub token cannot be empty.", nameof(token));

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/user");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        request.Headers.UserAgent.ParseAdd(UserAgentHeader);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await SharedHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub user verification failed with status {(int)response.StatusCode} ({response.ReasonPhrase}).", null, response.StatusCode);

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var login = GetStringProperty(root, "login");
        if (string.IsNullOrWhiteSpace(login))
            throw new InvalidDataException("GitHub API response did not include a user login.");

        var displayName = GetStringProperty(root, "name");
        var email = GetStringProperty(root, "email");
        var avatarUrl = GetStringProperty(root, "avatar_url");
        var htmlUrl = GetStringProperty(root, "html_url");
        var now = DateTimeOffset.UtcNow;

        return new GitHubAccountRecord
        {
            Id = Guid.NewGuid(),
            Label = string.IsNullOrWhiteSpace(displayName) ? login : displayName,
            Login = login,
            DisplayName = displayName,
            Email = email,
            GitHubUserId = root.TryGetProperty("id", out var userId) && userId.TryGetInt64(out var numericId) && numericId > 0 ? numericId : null,
            AvatarUrl = avatarUrl,
            HtmlUrl = htmlUrl,
            EncryptedToken = ProtectToken(token.Trim()),
            IsActive = false,
            AddedAtUtc = now,
            LastVerifiedUtc = now
        };
    }

    public static async Task<IReadOnlyList<GitHubRepoSummary>> ListRepositoriesAsync(string token, string? query = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("GitHub token cannot be empty.", nameof(token));

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/user/repos?per_page=50&sort=updated");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        request.Headers.UserAgent.ParseAdd(UserAgentHeader);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await SharedHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub repository listing failed with status {(int)response.StatusCode} ({response.ReasonPhrase}).", null, response.StatusCode);

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("GitHub repository response was not a JSON array.");

        var results = new List<GitHubRepoSummary>();
        var filter = query?.Trim();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var name = GetStringProperty(item, "name");
            var fullName = GetStringProperty(item, "full_name");
            var description = GetStringProperty(item, "description");
            var htmlUrl = GetStringProperty(item, "html_url");
            var cloneUrl = GetStringProperty(item, "clone_url");
            var isPrivate = item.TryGetProperty("private", out var privProp) && privProp.ValueKind == JsonValueKind.True;
            var language = GetStringProperty(item, "language");
            var stars = item.TryGetProperty("stargazers_count", out var starProp) && starProp.TryGetInt32(out var starVal) ? starVal : 0;
            var updatedAt = item.TryGetProperty("updated_at", out var updProp) && updProp.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(updProp.GetString(), out var parsedDate)
                ? parsedDate
                : DateTimeOffset.MinValue;

            if (!string.IsNullOrEmpty(filter))
            {
                var matches = name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || fullName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || description.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || language.Contains(filter, StringComparison.OrdinalIgnoreCase);
                if (!matches)
                    continue;
            }

            results.Add(new GitHubRepoSummary(
                name,
                fullName,
                description,
                htmlUrl,
                cloneUrl,
                isPrivate,
                language,
                stars,
                updatedAt));
        }

        return results;
    }

    public static (string UserName, string UserEmail) GetCurrentGlobalGitIdentity()
    {
        return (ReadGitConfigGlobal("user.name"), ReadGitConfigGlobal("user.email"));
    }

    public static void ConfigureGitCredentialHelperWithToken(string token)
    {
        var account = VerifyTokenAndFetchUserAsync(token).GetAwaiter().GetResult();
        SwitchActiveGitAccount(account, updateGlobalGitConfig: true);
    }

    private static string ReadGitConfigGlobal(string key) =>
        ReadGlobalValues((arguments, input) => ExecuteGit(arguments, input), key).LastOrDefault() ?? "";

    public static async Task CloneRepositoryAsync(string cloneUrl, string targetDirectory, string? token = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cloneUrl) || cloneUrl.Contains('\0'))
            throw new ArgumentException("Clone URL cannot be empty.", nameof(cloneUrl));

        var trimmedUrl = cloneUrl.Trim();
        if (trimmedUrl.StartsWith('-'))
            throw new ArgumentException("Clone URL cannot start with '-'.", nameof(cloneUrl));

        if (string.IsNullOrWhiteSpace(targetDirectory) || targetDirectory.Contains('\0'))
            throw new ArgumentException("Target directory cannot be empty.", nameof(targetDirectory));

        var fullTarget = Path.GetFullPath(targetDirectory);
        var parentDir = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        var gitExe = ResolveGitExe();
        var psi = new ProcessStartInfo(gitExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (!string.IsNullOrWhiteSpace(token))
        {
            var basicCreds = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token.Trim()));
            psi.Environment["GIT_CONFIG_COUNT"] = "1";
            psi.Environment["GIT_CONFIG_KEY_0"] = "http.extraheader";
            psi.Environment["GIT_CONFIG_VALUE_0"] = $"Authorization: Basic {basicCreds}";
        }

        psi.ArgumentList.Add("clone");
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(trimmedUrl);
        psi.ArgumentList.Add(fullTarget);

        using var process = Process.Start(psi) ?? throw new IOException("Failed to start git.exe process.");
        process.StandardInput.Close();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            _ = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                var safeErr = string.IsNullOrWhiteSpace(token) ? stderr : stderr.Replace(token.Trim(), "***", StringComparison.Ordinal);
                throw new IOException($"git clone failed (exit code {process.ExitCode}): {safeErr.Trim()}");
            }
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }

    private static string ResolveGitExe()
    {
        var gitExe = Commands.FindExe("git.exe");
        if (string.IsNullOrWhiteSpace(gitExe) || !File.Exists(gitExe))
            throw new IOException("git.exe was not found on PATH.");
        return gitExe;
    }

    private static string GetStorePath(string? dataDir)
    {
        var root = string.IsNullOrWhiteSpace(dataDir) ? Store.Root : Path.GetFullPath(dataDir);
        return Path.Combine(root, StoreFileName);
    }

    private static string GetStringProperty(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString() ?? "";
        return "";
    }

    private static byte[] TransformDpapi(byte[] input, bool decrypt)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("GitHub token protection requires Windows CurrentUser DPAPI.");

        var inputBlob = new DataBlob { Length = input.Length, Data = Marshal.AllocHGlobal(input.Length) };
        var outputBlob = new DataBlob();
        var entropy = new DataBlob { Length = DpapiEntropy.Length, Data = Marshal.AllocHGlobal(DpapiEntropy.Length) };
        try
        {
            Marshal.Copy(input, 0, inputBlob.Data, input.Length);
            Marshal.Copy(DpapiEntropy, 0, entropy.Data, DpapiEntropy.Length);
            var ok = decrypt
                ? CryptUnprotectData(ref inputBlob, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, 1, out outputBlob)
                : CryptProtectData(ref inputBlob, null, ref entropy, IntPtr.Zero, IntPtr.Zero, 1, out outputBlob);
            if (!ok)
                throw new CryptographicException("Failed to protect or unprotect GitHub token using Windows DPAPI.", new Win32Exception(Marshal.GetLastWin32Error()));
            if (outputBlob.Length is < 1 or > 32768)
                throw new CryptographicException("DPAPI returned an invalid buffer length.");

            var result = new byte[outputBlob.Length];
            Marshal.Copy(outputBlob.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            Marshal.Copy(new byte[inputBlob.Length], 0, inputBlob.Data, inputBlob.Length);
            Marshal.FreeHGlobal(inputBlob.Data);
            Marshal.FreeHGlobal(entropy.Data);
            if (outputBlob.Data != IntPtr.Zero)
            {
                if (outputBlob.Length is > 0 and <= 32768)
                    Marshal.Copy(new byte[outputBlob.Length], 0, outputBlob.Data, outputBlob.Length);
                _ = LocalFree(outputBlob.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Length;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
