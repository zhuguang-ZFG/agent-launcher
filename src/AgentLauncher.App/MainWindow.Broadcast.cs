using System.Windows;
using AgentLauncher.Core;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private const string BroadcastActionTitle = "向多个窗格广播输入…";
    private static readonly TimeSpan BroadcastWriteTimeout = TimeSpan.FromSeconds(2);

    internal Task<bool> SendWorkbenchContextAsync(string title, string text)
    {
        var targets = workbenchPanes.Where(CanReceiveBroadcast).Select(pane => (pane.Id, Label: $"{pane.Plan.Name} · {pane.Plan.Cwd}")).ToArray();
        if (targets.Length == 0) throw new InvalidOperationException("请先启动一个可接收输入的内置 Agent 窗格。");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 100_000) throw new InvalidOperationException("上下文为空或超过 100000 字符，请缩短日志后重试。");
        var form = new FormWindow(Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? this, title,
            [("target", "接收上下文的 Agent", targets[0].Id.ToString(), false), ("text", "核对后粘贴", text, true)],
            "确认后只粘贴到所选窗格，不附加回车。请检查内容中是否包含密钥。未开启括号粘贴的终端，多行换行仍可能立即执行，届时会再次提示。",
            choices: new() { ["target"] = targets.Select(target => (target.Id.ToString(), target.Label)).ToArray() }, applyLabel: "粘贴到所选 Agent");
        form.ApplyAsync = async draft =>
        {
            var id = Guid.Parse(draft.ReadValue("target"));
            var target = targets.Single(item => item.Id == id);
            if (!workbenchPanes.Any(pane => pane.Id == id && CanReceiveBroadcast(pane))) throw new InvalidOperationException("所选 Agent 已退出或断开，请重新选择。");
            return await BroadcastToWorkbenchPanesAsync([target], draft.ReadValue("text"), false, names =>
                MessageBox.Show(form, "终端未启用括号粘贴，换行可能立即执行。确认粘贴到：\n" + string.Join("\n", names), "确认多行粘贴", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK);
        };
        return Task.FromResult(form.ShowDialog() == true);
    }

    private bool CanReceiveBroadcast(WorkbenchPaneView pane) =>
        !IsRemotePlan(pane.Plan) && IsActiveWorkbenchStatus(pane.Status)
        && embeddedViews.TryGetValue(pane.Id, out var view) && view.ReceivedSnapshot && PaneInputUnavailable(view) is null;

    private bool CanBroadcastWorkbenchInput() =>
        !closeRequested && !showingManagement && windowMode == MainWindowMode.Workbench
        && workbenchPanes.Any(CanReceiveBroadcast);

    private void UpdateWorkbenchAddButton()
    {
        var full = workbenchPanes.Count >= WorkbenchLayout.MaxPanes;
        AddPaneButton.IsEnabled = windowMode == MainWindowMode.Workbench && (!full || CanBroadcastWorkbenchInput());
        AddPaneButton.ToolTip = full
            ? StartPageSurface.CapDenied + (AddPaneButton.IsEnabled ? " 可向已有窗格广播输入。" : "")
            : "添加项目、打开命令行或向多个窗格广播输入";
    }

    private Task OpenWorkbenchBroadcastAsync()
    {
        if (!CanBroadcastWorkbenchInput())
        {
            ProgressText.Text = "当前没有可接收输入的工作台窗格。";
            return Task.CompletedTask;
        }
        var targets = workbenchPanes.Where(CanReceiveBroadcast)
            .Select(pane => (pane.Id, Label: $"{workbenchPanes.IndexOf(pane) + 1:00} · {pane.Plan.Name} · {pane.Plan.Cwd}")).ToArray();
        var fields = new List<(string Key, string Label, string Value, bool Multiline)>
        {
            ("prompt", "提示词", "", true), ("enter", "发送后同时按回车", "false", false)
        };
        fields.AddRange(targets.Select(target => (target.Id.ToString(), target.Label, "true", false)));
        var dialog = new FormWindow(this, "向多个窗格广播输入", [.. fields], "",
            bools: [.. fields.Where(field => !field.Multiline).Select(field => field.Key)], applyLabel: "发送");
        dialog.ApplyAsync = async form =>
        {
            var selected = targets.Where(target => form.ReadValue(target.Id.ToString()) == "true").ToArray();
            var prompt = form.ReadValue("prompt");
            if (selected.Length == 0 || string.IsNullOrWhiteSpace(prompt))
            {
                form.SetError(selected.Length == 0 ? "请选择至少一个窗格。" : "请输入要广播的提示词。");
                return false;
            }
            var pressEnter = form.ReadValue("enter") == "true";
            if (await BroadcastToWorkbenchPanesAsync(selected, prompt, pressEnter, names =>
                MessageBox.Show(form, "以下窗格未启用括号粘贴，多行内容中的换行可能立即执行命令。继续发送到所选窗格？\n\n" + string.Join("\n", names),
                    "确认多行广播", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK))
                return true;
            form.SetError("已取消本次发送，可以修改提示词或接收窗格。");
            return false;
        };
        dialog.ShowDialog();
        return Task.CompletedTask;
    }

    private async Task<bool> BroadcastToWorkbenchPanesAsync((Guid Id, string Label)[] targets, string prompt,
        bool pressEnter, Func<string[], bool> confirmMultiline)
    {
        PaneView? Resolve(Guid id)
        {
            var pane = workbenchPanes.FirstOrDefault(pane => pane.Id == id);
            return !closeRequested && pane is not null && CanReceiveBroadcast(pane) ? embeddedViews[id] : null;
        }
        var unbracketed = targets.Where(target => Resolve(target.Id) is { } view
            && TerminalInput.RequiresPasteConfirmation(prompt, view.Card.Applied?.BracketedPaste == true)).ToArray();
        if (unbracketed.Length > 0 && !confirmMultiline(unbracketed.Select(target => target.Label).ToArray())) return false;
        var confirmed = unbracketed.Select(target => target.Id).ToHashSet();
        var failed = new List<string>();
        foreach (var target in targets)
        {
            // Modal confirmation and previous writes can pump the dispatcher. Recheck the exact attempt and its mode before each write.
            var view = Resolve(target.Id);
            if (view is null) { failed.Add(target.Label + "（已退出或断开）"); continue; }
            var bracketed = view.Card.Applied?.BracketedPaste == true;
            var bytes = TerminalInput.Paste(prompt, bracketed, confirmed.Contains(target.Id));
            if (bytes is null) { failed.Add(target.Label + "（粘贴模式已更改，需要重新确认）"); continue; }
            if (bytes.Length == 0 || bracketed && bytes.Length == "\u001b[200~\u001b[201~".Length)
            { failed.Add(target.Label + "（清除控制字符后没有可输入的内容）"); continue; }
            if (pressEnter) bytes = [.. bytes, .. TerminalInput.Key(TerminalKey.Enter, false)];
            if (!await WritePaneInputAsync(view, bytes, BroadcastWriteTimeout)) { failed.Add(target.Label + "（" + view.Status.Text + "）"); continue; }
            view.Card.ResumeInput();
        }
        ProgressText.Text = $"广播已写入 {targets.Length - failed.Count}/{targets.Length} 个窗格。";
        if (failed.Count > 0) ErrorText.Text = "广播未完成：" + string.Join("\n", failed);
        return failed.Count == 0;
    }
}
