using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class DevUtilitiesChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("DEV01 SensitiveTextRedactor redacts API keys, Bearer headers, user paths, emails, phones, and handles empty input", () =>
        {
            var empty = SensitiveTextRedactor.Redact(null);
            Assert(empty.RedactedText == "" && empty.ReplacementCount == 0 && empty.MatchedCategories.Count == 0, "Null input should return empty result.");

            var blank = SensitiveTextRedactor.Redact("");
            Assert(blank.RedactedText == "" && blank.ReplacementCount == 0 && blank.MatchedCategories.Count == 0, "Empty input should return empty result.");

            var sample = string.Join('\n',
                "openai=sk-proj-abc1234567890XYZ",
                "gemini=AIzaSyDummyKeyValue1234567890",
                "github=ghp_1234567890abcdefghij123456",
                "slack=xoxb-123456789012-123456789012-abcdef",
                "Authorization: Bearer tok_secret_value_987654",
                @"path=C:\Users\alice\Documents\secret.txt",
                "contact=alice.dev@example.com phone=+86-13812345678");

            var result = SensitiveTextRedactor.Redact(sample);
            Assert(!result.RedactedText.Contains("sk-proj-abc1234567890XYZ", StringComparison.Ordinal), "OpenAI key was not redacted.");
            Assert(!result.RedactedText.Contains("AIzaSyDummyKeyValue1234567890", StringComparison.Ordinal), "Google API key was not redacted.");
            Assert(!result.RedactedText.Contains("ghp_1234567890abcdefghij123456", StringComparison.Ordinal), "GitHub token was not redacted.");
            Assert(!result.RedactedText.Contains("xoxb-123456789012-123456789012-abcdef", StringComparison.Ordinal), "Slack token was not redacted.");
            Assert(!result.RedactedText.Contains("tok_secret_value_987654", StringComparison.Ordinal), "Bearer token was not redacted.");
            Assert(result.RedactedText.Contains(@"C:\Users\<USER>\Documents\secret.txt", StringComparison.Ordinal), "Windows user path was not redacted.");
            Assert(!result.RedactedText.Contains("alice.dev@example.com", StringComparison.Ordinal), "Email was not redacted.");
            Assert(!result.RedactedText.Contains("13812345678", StringComparison.Ordinal), "Phone number was not redacted.");
            Assert(result.ReplacementCount >= 8, $"Expected >= 8 replacements, got {result.ReplacementCount}.");
            Assert(result.MatchedCategories.Contains("ApiKey") && result.MatchedCategories.Contains("BearerToken") && result.MatchedCategories.Contains("PrivatePath"), "Missing expected redaction categories.");
        });

        test("DEV02 LocalStaticFileServer serves files, lists directories, blocks traversal and reparse points", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-devutils-" + Guid.NewGuid().ToString("N"));
            var outside = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-outside-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(outside);
            try
            {
                var textFile = Path.Combine(root, "hello.txt");
                File.WriteAllText(textFile, "hello-agent-launcher");
                var binFile = Path.Combine(root, "data.bin");
                File.WriteAllBytes(binFile, [1, 2, 3, 4]);
                var outsideFile = Path.Combine(outside, "secret.txt");
                File.WriteAllText(outsideFile, "outside-secret");

                var junctionPath = Path.Combine(root, "link-outside");
                var junctionCreated = TryCreateDirectoryJunction(junctionPath, outside);

                var port = AllocateLoopbackPort();
                var options = new StaticShareOptions { RootDirectory = root, Port = port, LoopbackOnly = true };
                RunServerChecksAsync(options, junctionCreated).GetAwaiter().GetResult();
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
                try { if (Directory.Exists(outside)) Directory.Delete(outside, true); } catch { }
            }
        });
    }

    private static async Task RunServerChecksAsync(StaticShareOptions options, bool junctionCreated)
    {
        await using var server = new LocalStaticFileServer(options);
        server.Start();

        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

        var txtResp = await client.GetAsync(server.BaseUrl + "hello.txt");
        Assert(txtResp.StatusCode == HttpStatusCode.OK, $"Expected 200 for hello.txt, got {txtResp.StatusCode}.");
        Assert(txtResp.Headers.TryGetValues("X-Content-Type-Options", out var nosniff) && nosniff.Contains("nosniff"), "Missing X-Content-Type-Options: nosniff.");
        var txtBody = await txtResp.Content.ReadAsStringAsync();
        Assert(txtBody == "hello-agent-launcher", "Unexpected hello.txt content.");

        var binResp = await client.GetAsync(server.BaseUrl + "data.bin");
        Assert(binResp.StatusCode == HttpStatusCode.OK, $"Expected 200 for data.bin, got {binResp.StatusCode}.");
        var binBytes = await binResp.Content.ReadAsByteArrayAsync();
        Assert(binBytes.SequenceEqual(new byte[] { 1, 2, 3, 4 }), "Unexpected data.bin bytes.");

        var listResp = await client.GetAsync(server.BaseUrl);
        Assert(listResp.StatusCode == HttpStatusCode.OK, $"Expected 200 for directory listing, got {listResp.StatusCode}.");
        var listHtml = await listResp.Content.ReadAsStringAsync();
        Assert(listHtml.Contains("hello.txt", StringComparison.Ordinal) && listHtml.Contains("data.bin", StringComparison.Ordinal), "Directory listing missing files.");

        var traversalResp = await client.GetAsync(server.BaseUrl + "..%2Fsecret.txt");
        Assert(traversalResp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest, $"Expected 403/400 for traversal, got {traversalResp.StatusCode}.");

        var backslashResp = await client.GetAsync(server.BaseUrl + "..%5Csecret.txt");
        Assert(backslashResp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest, $"Expected 403/400 for backslash traversal, got {backslashResp.StatusCode}.");

        if (junctionCreated)
        {
            var junctionResp = await client.GetAsync(server.BaseUrl + "link-outside/secret.txt");
            Assert(junctionResp.StatusCode == HttpStatusCode.Forbidden, $"Expected 403 for junction target, got {junctionResp.StatusCode}.");
        }
    }

    private static int AllocateLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static bool TryCreateDirectoryJunction(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
