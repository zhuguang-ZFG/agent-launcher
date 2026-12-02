using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;
using Microsoft.Win32;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private static string? ResolveTerminalPath(string directory, string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Contains("://", StringComparison.Ordinal)) return null;
        try
        {
            var full = Path.GetFullPath(candidate, directory);
            // Inspect drive paths only. Terminal output must never initiate a UNC/device lookup on hover.
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.AsSpan(2).Contains(':')) return null;
            return File.Exists(full) || Directory.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) { return null; }
    }

    private static async Task OpenTerminalLinkAsync(TerminalLinkHit link)
    {
        if (link.Kind == TerminalLinkKind.ExternalUrl)
        {
            if (!TerminalText.IsSafeExternalUrl(link.Target)) throw new IOException("请使用 HTTP 或 HTTPS 链接。");
            Process.Start(new ProcessStartInfo(link.Target) { UseShellExecute = true })?.Dispose();
            return;
        }
        await Task.Run(() =>
        {
            if (Directory.Exists(link.Target)) CodeEditors.OpenDirectoryInExplorer(link.Target);
            else CodeEditors.LaunchEditorOrReveal(link.Target, link.Line, link.Column);
        });
    }

    private MenuItem TranscriptMenuItem(Guid id)
    {
        var item = new MenuItem { Header = "导出终端输出…" };
        item.Click += async (_, _) => await GuardAsync(() => SaveTranscriptAsync(id));
        return item;
    }

    private static async Task<string> ReadPaneTranscriptAsync(PaneView view)
    {
        var snapshot = view.Card.Applied ?? throw new IOException("终端尚未收到画面。");
        var reason = "终端已断开";
        if (view.Client is { } client)
        {
            try { return await client.ReadTranscriptAsync(view.Stop.Token); }
            catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException) { reason = ex.Message; }
        }
        return TerminalText.BuildTranscript([], snapshot.Visible, snapshot.Columns, "# 仅导出最后收到的终端画面。" + reason);
    }

    private async Task SaveTranscriptAsync(Guid id)
    {
        if (!embeddedViews.TryGetValue(id, out var view) || view.Card.Applied is null) throw new IOException("终端尚未收到可导出的画面。");
        var dialog = new SaveFileDialog
        {
            Title = "导出终端输出", Filter = "终端日志 (*.log)|*.log|文本文件 (*.txt)|*.txt",
            DefaultExt = ".log", FileName = $"terminal-{DateTime.Now:yyyyMMdd-HHmmss}"
        };
        if (dialog.ShowDialog(this) != true) return;
        var transcript = await ReadPaneTranscriptAsync(view);
        var destination = dialog.FileName;
        var staged = Path.Combine(Path.GetDirectoryName(destination)!, ".terminal-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllTextAsync(staged, transcript, new UTF8Encoding(false), view.Stop.Token);
            File.Move(staged, destination, true);
        }
        finally { File.Delete(staged); }
        view.Status.Text = "已导出终端输出到 " + destination;
    }
}
