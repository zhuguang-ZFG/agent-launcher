using System.IO.Pipes;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class WorkbenchPracticalChecks
{
    public static void Run(Action<string, Action> test, string temp)
    {
        test("PW01 paste store saves PNG atomically and prunes expired or excess screenshots", () =>
        {
            var dir = Path.Combine(temp, "paste-store-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
            var expired = Path.Combine(dir, "paste-20261101-000000-000-aaaaaa.png");
            File.WriteAllBytes(expired, [1, 2, 3]);
            File.SetLastWriteTimeUtc(expired, now.AddDays(-10).UtcDateTime);
            var unrelated = Path.Combine(dir, "paste-reference.png");
            File.WriteAllBytes(unrelated, [4]);
            File.SetLastWriteTimeUtc(unrelated, now.AddDays(-15).UtcDateTime);

            for (var i = 0; i < TerminalPasteStore.MaxRetainedFiles + 2; i++)
            {
                var p = Path.Combine(dir, $"paste-20261202-110000-{i:D3}.png");
                File.WriteAllBytes(p, [9]);
                File.SetLastWriteTimeUtc(p, now.AddHours(-1).AddMilliseconds(i).UtcDateTime);
            }
            var saved = TerminalPasteStore.SavePngBytes([1, 2], dir, now);
            var second = TerminalPasteStore.SavePngBytes([3, 4], dir, now);
            if (Path.GetFileName(saved) != "paste-20261202-120000-000.png" || saved == second
                || !File.ReadAllBytes(saved).SequenceEqual(new byte[] {1, 2})
                || !File.ReadAllBytes(second).SequenceEqual(new byte[] {3, 4}))
                throw new Exception("截图命名、内容或同毫秒保存错误");
            if (File.Exists(expired) || File.Exists(Path.Combine(dir, "paste-20261202-110000-003.png"))
                || !File.Exists(unrelated) || Directory.GetFiles(dir).Length != TerminalPasteStore.MaxRetainedFiles + 1)
                throw new Exception("截图的七天保留期限、最近 100 张或其他文件的保留有误");
        });

        test("PW02 editor discovery resolves GUI binary, builds safe --goto args, and formats quiet git badge", () =>
        {
            var fakeRoot = Path.Combine(temp, "fake-editors-" + Guid.NewGuid().ToString("N"));
            var cursorApp = Directory.CreateDirectory(Path.Combine(fakeRoot, "cursor")).FullName;
            var cursorBin = Directory.CreateDirectory(Path.Combine(cursorApp, "resources", "app", "bin")).FullName;
            var cursorExe = Path.Combine(cursorApp, "Cursor.exe");
            File.WriteAllBytes(cursorExe, [0x4D, 0x5A]);
            File.WriteAllText(Path.Combine(cursorBin, "cursor.cmd"), "@echo off\r\n");

            var otherBin = Directory.CreateDirectory(Path.Combine(fakeRoot, "editor bin")).FullName;
            foreach (var binary in new[] { "Code.exe", "Windsurf.exe", "Qoder.exe", "Trae.exe" })
                File.WriteAllBytes(Path.Combine(otherBin, binary), [0x4D, 0x5A]);
            File.WriteAllText(Path.Combine(otherBin, "cursor.cmd"), "@echo off\r\n");
            var found = CodeEditors.Discover([otherBin, cursorBin], includeDefaultLocations: false);
            if (!found.Select(editor => editor.Name).SequenceEqual(["Cursor", "VS Code", "Windsurf", "Qoder", "Trae"])
                || !string.Equals(found[0].Executable, cursorExe, StringComparison.OrdinalIgnoreCase))
                throw new Exception($"editor discovery mismatch: count={found.Count}");

            var gotoArgs = CodeEditors.BuildOpenArguments(found[0], @"D:\repo\src\App.cs", line: 42, column: 7);
            if (!gotoArgs.SequenceEqual(["--goto", @"D:\repo\src\App.cs:42:7"]))
                throw new Exception($"unexpected goto args: {string.Join("|", gotoArgs)}");
            if (!CodeEditors.BuildOpenArguments(found[^1], @"D:\repo\App.cs", 42, 7).SequenceEqual([@"D:\repo\App.cs"]))
                throw new Exception("Trae received an unsupported --goto argument");

            var sourceFile = Path.Combine(otherBin, "编辑, A & B.cs");
            File.WriteAllText(sourceFile, "");
            var editorFile = CodeEditors.CreateOpenStartInfo(sourceFile, 42, 7, () => found[0]);
            var editorFolder = CodeEditors.CreateOpenStartInfo(otherBin, 42, 7, () => found[0]);
            var fallbackFolder = CodeEditors.CreateOpenStartInfo(otherBin, null, null, () => null);
            if (editorFile.FileName != cursorExe || editorFile.UseShellExecute
                || !editorFile.ArgumentList.SequenceEqual(["--goto", sourceFile + ":42:7"])
                || !editorFolder.ArgumentList.SequenceEqual([otherBin]) || editorFolder.FileName != cursorExe
                || fallbackFolder.Arguments != $"\"{otherBin}\"" || fallbackFolder.UseShellExecute)
                throw new Exception("editor file, folder or Explorer fallback arguments lost the target");
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (fallbackFolder.FileName != explorer) throw new Exception("folder fallback did not open Explorer");
            void AssertReveal(string path, Func<CodeEditorCandidate?> detectEditor)
            {
                var reveal = CodeEditors.CreateOpenStartInfo(path, 42, 7, detectEditor);
                if (reveal.FileName != explorer || reveal.UseShellExecute || reveal.Arguments != $"/select,\"{path}\"")
                    throw new Exception("expected a quoted selection in Explorer for " + path);
            }
            AssertReveal(sourceFile, () => null);
            foreach (var extension in new[] { ".exe", ".CMD", ".bat", ".ps1", ".vbs", ".msi", ".com", ".scr", ".lnk" })
            {
                var dangerousFile = Path.ChangeExtension(sourceFile, extension);
                File.WriteAllText(dangerousFile, "");
                AssertReveal(dangerousFile, () => throw new Exception("dangerous file reached editor discovery"));
            }

            var cleanBadge = CodeEditors.FormatGitPaneBadge(new WorkspaceChangeList(true, "main...origin/main [ahead 1]", [], ""));
            var dirtyBadge = CodeEditors.FormatGitPaneBadge(new WorkspaceChangeList(true, "launcher/abc/1", [" M a.cs", "?? b.cs"], ""));
            var failBadge = CodeEditors.FormatGitPaneBadge(WorkspaceChangeList.Fail("not git"));
            var unbornBadge = CodeEditors.FormatGitPaneBadge(new WorkspaceChangeList(true, "No commits yet on feature/new", [], ""));
            var detachedBadge = CodeEditors.FormatGitPaneBadge(new WorkspaceChangeList(true, "HEAD (no branch)", [], ""));
            if (cleanBadge != "main" || dirtyBadge != "launcher/abc/1 · 2 项改动" || failBadge != "" || unbornBadge != "feature/new" || detachedBadge != "detached")
                throw new Exception($"git badge mismatch: '{cleanBadge}' / '{dirtyBadge}' / '{failBadge}'");
        });
        test("PW04 legacy host exports every retained line and preserves the latest concurrent search",
            () => CheckLegacyExportAsync().GetAwaiter().GetResult());
    }

    private static async Task CheckLegacyExportAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var attempt = Guid.NewGuid();
        await using var server = new NamedPipeServerStream(TerminalPipeClient.PipeName(attempt), PipeDirection.InOut,
            1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var connection = server.WaitForConnectionAsync(token);
        await using var client = await TerminalPipeClient.ConnectAsync(attempt, TimeSpan.FromSeconds(3), token);
        await connection;

        var viewport = new TaskCompletionSource<TerminalReadback>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pump = client.PumpAsync(_ => Task.CompletedTask, token, page =>
        {
            viewport.TrySetResult(page);
            return Task.CompletedTask;
        });
        var screen = new TerminalScreen(32, 4);
        var lines = Enumerable.Range(1, 14).Select(i => $"line{i:D2}").ToArray();
        screen.Feed(string.Join("\r\n", lines));
        async Task<TerminalReadRequest> NextRequest()
        {
            var bytes = await TerminalWire.ReadFrameAsync(server, token);
            return TerminalWire.Decode(bytes ?? [])?.Request ?? throw new IOException("Missing read request");
        }
        async Task Reply(TerminalReadRequest request)
        {
            // The old host ignores the unknown JSON property and services only the regular viewport mailbox.
            var page = screen.Readback(request with { TranscriptId = null });
            await server.WriteAsync(TerminalWire.Frame(TerminalWire.EncodeReadback(page)), token);
        }

        using var abandoned = CancellationTokenSource.CreateLinkedTokenSource(token);
        var canceledExport = client.ReadTranscriptAsync(abandoned.Token);
        var stale = await NextRequest();
        abandoned.Cancel();
        try { await canceledExport; throw new Exception("Expected canceled export"); }
        catch (OperationCanceledException) when (abandoned.IsCancellationRequested) { }

        var export = client.ReadTranscriptAsync(token);
        var first = await NextRequest();
        if (first.RequestId == stale.RequestId) throw new Exception("Export reused a stale page ID");
        await Reply(stale);
        await client.SendReadAsync(new TerminalReadRequest(1, 0, "line01"), token);
        await client.SendReadAsync(new TerminalReadRequest(2, 0, "line08"), token);
        await Reply(first);
        var pages = 1;
        while (true)
        {
            var request = await NextRequest();
            if (request.TranscriptId is null)
            {
                if (request.Search != "line08" || request.RequestId != 2) throw new Exception("Deferred search was replaced");
                await Reply(request);
                break;
            }
            pages++;
            await Reply(request);
        }
        var searchPage = await viewport.Task.WaitAsync(token);
        if (pages != 4 || await export != string.Join(Environment.NewLine, lines) + Environment.NewLine ||
            searchPage.RequestId != 2 || searchPage.MatchLine != 7)
            throw new Exception("Legacy history or viewport was corrupted");
        await server.DisposeAsync();
        await pump.WaitAsync(token);
    }
}
