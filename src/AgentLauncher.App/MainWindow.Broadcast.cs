using System.Windows;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private const string BroadcastActionTitle = "向多个窗格广播输入…";
    private static readonly TimeSpan BroadcastWriteTimeout = TimeSpan.FromSeconds(2);

    private enum BroadcastDelivery { Written, NotWritten, Unknown }
    private sealed record BroadcastRecipient(Guid Id, string Label, BroadcastDelivery Delivery, string Detail = "");
    private sealed record BroadcastResult(bool Canceled, BroadcastRecipient[] Recipients)
    {
        public bool Complete => !Canceled && Recipients.Length > 0 && Recipients.All(item => item.Delivery == BroadcastDelivery.Written);
        public string Describe()
        {
            var sections = new List<string>();
            if (Canceled) sections.Add("已取消此次发送，此次没有写入新的输入。");
            foreach (var (state, title) in new[]
            {
                (BroadcastDelivery.Written, "已写入（重试不会重复发送）："),
                (BroadcastDelivery.NotWritten, "未写入（可重试）："),
                (BroadcastDelivery.Unknown, "送达未知（不会重发，请先核对终端）：")
            })
            {
                var items = Recipients.Where(item => item.Delivery == state).ToArray();
                if (items.Length > 0) sections.Add(title + "\n" + string.Join("\n", items.Select(item => item.Label + (item.Detail.Length == 0 ? "" : "（" + item.Detail + "）"))));
            }
            return string.Join("\n\n", sections);
        }
    }
    private sealed class BroadcastAttempt
    {
        public string? Prompt { get; private set; }
        public bool PressEnter { get; private set; }
        public Dictionary<Guid, BroadcastRecipient> Submitted { get; } = [];
        public void ValidatePayload(string prompt, bool pressEnter)
        {
            if (Prompt is not null && (Prompt != prompt || PressEnter != pressEnter))
                throw new InvalidOperationException("本次输入已开始发送，不能修改内容或回车选项后继续重试。请核对各窗格结果；发送新内容请关闭后重新打开广播或粘贴窗口。");
        }
        public void BeginSubmission((Guid Id, string Label) target, string prompt, bool pressEnter)
        {
            Prompt = prompt; PressEnter = pressEnter;
            Submitted[target.Id] = new(target.Id, target.Label, BroadcastDelivery.Unknown, "输入已提交，是否送达尚未确认");
        }
    }

    private static bool ApplyBroadcastResult(FormWindow form, BroadcastResult result)
    {
        if (result.Complete) return true;
        form.SetError(result.Describe());
        return false;
    }

    internal Task<bool> SendWorkbenchContextAsync(string title, string text)
    {
        var targets = workbenchPanes.Where(CanReceiveBroadcast).Select(pane => (pane.Id, Label: $"{pane.Plan.Name} · {pane.Plan.Cwd}")).ToArray();
        if (targets.Length == 0) throw new InvalidOperationException("请先启动一个可接收输入的内置 Agent 窗格。");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 100_000) throw new InvalidOperationException("上下文为空或超过 100000 字符，请缩短日志后重试。");
        var form = new FormWindow(Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? this, title,
            [("target", "接收上下文的 Agent", targets[0].Id.ToString(), false), ("text", "核对后粘贴", text, true)],
            "确认后只粘贴到所选窗格，不附加回车。请检查内容中是否包含密钥。未开启括号粘贴的终端，多行换行仍可能立即执行，届时会再次提示。",
            choices: new() { ["target"] = targets.Select(target => (target.Id.ToString(), target.Label)).ToArray() }, applyLabel: "粘贴到所选 Agent");
        var attempt = new BroadcastAttempt();
        form.ApplyAsync = async draft =>
        {
            var id = Guid.Parse(draft.ReadValue("target"));
            var target = targets.Single(item => item.Id == id);
            var result = await BroadcastToWorkbenchPanesAsync([target], draft.ReadValue("text"), false, names =>
                MessageBox.Show(form, "终端未启用括号粘贴，换行可能立即执行。确认粘贴到：\n" + string.Join("\n", names), "确认多行粘贴", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK, attempt);
            return ApplyBroadcastResult(form, result);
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
        var attempt = new BroadcastAttempt();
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
            var result = await BroadcastToWorkbenchPanesAsync(selected, prompt, pressEnter, names =>
                MessageBox.Show(form, "以下窗格未启用括号粘贴，多行内容中的换行可能立即执行命令。继续发送到所选窗格？\n\n" + string.Join("\n", names),
                    "确认多行广播", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK, attempt);
            return ApplyBroadcastResult(form, result);
        };
        dialog.ShowDialog();
        return Task.CompletedTask;
    }

    private async Task<BroadcastResult> BroadcastToWorkbenchPanesAsync((Guid Id, string Label)[] targets, string prompt,
        bool pressEnter, Func<string[], bool> confirmMultiline, BroadcastAttempt? attempt = null)
    {
        attempt ??= new BroadcastAttempt();
        attempt.ValidatePayload(prompt, pressEnter);
        PaneView? Resolve(Guid id)
        {
            var pane = workbenchPanes.FirstOrDefault(pane => pane.Id == id);
            return !closeRequested && pane is not null && CanReceiveBroadcast(pane) ? embeddedViews[id] : null;
        }
        var unbracketed = targets.Where(target => !attempt.Submitted.ContainsKey(target.Id) && Resolve(target.Id) is { } view
            && TerminalInput.RequiresPasteConfirmation(prompt, view.Card.Applied?.BracketedPaste == true)).ToArray();
        if (unbracketed.Length > 0 && !confirmMultiline(unbracketed.Select(target => target.Label).ToArray()))
            return new(true, targets.Where(target => attempt.Submitted.ContainsKey(target.Id)).Select(target => attempt.Submitted[target.Id]).ToArray());
        var confirmed = unbracketed.Select(target => target.Id).ToHashSet();
        var results = new List<BroadcastRecipient>();
        foreach (var target in targets)
        {
            if (attempt.Submitted.TryGetValue(target.Id, out var previous)) { results.Add(previous); continue; }
            void NotWritten(string detail) => results.Add(new(target.Id, target.Label, BroadcastDelivery.NotWritten, detail));
            // Modal confirmation and previous writes can pump the dispatcher. Recheck the exact attempt and its mode before each write.
            var view = Resolve(target.Id);
            if (view is null) { NotWritten("已退出或断开"); continue; }
            var bracketed = view.Card.Applied?.BracketedPaste == true;
            var bytes = TerminalInput.Paste(prompt, bracketed, confirmed.Contains(target.Id));
            if (bytes is null) { NotWritten("粘贴模式已更改，需要重新确认"); continue; }
            if (bytes.Length == 0 || bracketed && bytes.Length == "\u001b[200~\u001b[201~".Length)
            { NotWritten("清除控制字符后没有可输入的内容"); continue; }
            if (pressEnter) bytes = [.. bytes, .. TerminalInput.Key(TerminalKey.Enter, false)];
            if (bytes.Length > TerminalPipeClient.MaxInput) { NotWritten("输入超过单次 64 KiB 上限，请缩短内容"); continue; }
            if (bytes.Length > TerminalPipeClient.MaxInput - view.PendingBytes) { NotWritten("输入尚在发送，请稍后重试"); continue; }
            // Once the pipe write begins, failure cannot prove that no input reached the terminal.
            attempt.BeginSubmission(target, prompt, pressEnter);
            var written = await WritePaneInputAsync(view, bytes, BroadcastWriteTimeout);
            var result = new BroadcastRecipient(target.Id, target.Label, written ? BroadcastDelivery.Written : BroadcastDelivery.Unknown,
                written ? "" : view.Status.Text);
            attempt.Submitted[target.Id] = result;
            results.Add(result);
            if (written) view.Card.ResumeInput();
        }
        var outcome = new BroadcastResult(false, [.. results]);
        ProgressText.Text = $"广播已写入 {results.Count(item => item.Delivery == BroadcastDelivery.Written)}/{targets.Length} 个窗格。";
        if (!outcome.Complete) ErrorText.Text = outcome.Describe();
        return outcome;
    }
}
