using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

// Terminal window recall: each launched batch lives in one Windows Terminal window whose title follows
// the focused pane's --title ("NN  名称 · 目录", composed by TerminalAppearance.AddPaneArguments).
public partial class MainWindow
{
    private async void FocusTerminalWindow(Guid batchId,Guid? attemptId=null)=>await GuardAsync(()=>FocusTerminalAsync(batchId,attemptId));

    private async Task FocusTerminalAsync(Guid batchId,Guid? attemptId=null)
    {
        var plans=(status?.Entries??[]).Where(entry=>entry.Plan.BatchId==batchId).Select(entry=>entry.Plan).ToArray();
        var selected=attemptId is null?plans.FirstOrDefault():plans.FirstOrDefault(plan=>plan.Id==attemptId);
        if(selected is null){ProgressText.Text="没有可核对的终端记录，请刷新运行列表。";return;}
        var reference=await Task.Run(()=>Store.Read<TerminalPaneReference>(System.IO.Path.Combine(Store.Root,"attempts",selected.Id.ToString("N"),"terminal.json")));
        var windowOnly=UsesExternalWindowOnlyReference(reference,selected);
        if(!windowOnly&&await TryShowEmbeddedAsync(selected))return;
        var titles=plans.Select(TerminalAppearance.PaneTitle).Distinct().ToArray();
        var handle=await Task.Run(()=>TerminalWindowFinder.Find(titles));
        if(handle==IntPtr.Zero){ProgressText.Text="未找到该批次的唯一终端窗口；窗口可能已关闭或标题已更改，请从任务栏选择终端。";return;}
        if(windowOnly)
        {
            var focused=TerminalWindowFinder.Focus(handle);
            ProgressText.Text=focused?"已定位批次窗口，请选择重新挂接的工作 Shell 标签页；原 Agent 对话未自动恢复。":"已找到批次窗口，请从任务栏选择重新挂接的工作 Shell 标签页；原 Agent 对话未自动恢复。";
            return;
        }
        if(attemptId is not null)
        {
            if(reference is not null&&!reference.FocusWindowOnly&&reference.AttemptId==selected.Id&&reference.BatchId==batchId&&reference.PaneId is >=0 and <16)
            {
                // Recall an existing external attempt even if the preference has since changed to embedded.
                var terminalPath=config.TerminalPath;
                var terminal=await Task.Run(()=>Commands.Terminal(terminalPath));
                using var process=await Task.Run(()=>
                {
                    // A missing named WT window would create an empty one. Refuse when title evidence changed.
                    if(TerminalWindowFinder.Find(titles)!=handle)return null;
                    return Process.Start(Commands.TerminalFocusStartInfo(terminal,reference))??throw new System.IO.IOException("无法请求切换窗格。");
                });
                if(process is null){ProgressText.Text="终端窗口已变化，请刷新后重试。";return;}
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){ProgressText.Text="已请求切换窗格，但终端尚未确认，请从任务栏核对。";return;}
                for(var i=0;i<10&&TerminalWindowFinder.Find([TerminalAppearance.PaneTitle(selected)])!=handle;i++)await Task.Delay(50);
                if(process.ExitCode!=0||TerminalWindowFinder.Find([TerminalAppearance.PaneTitle(selected)])!=handle)
                {TerminalWindowFinder.Focus(handle);ProgressText.Text="已找到批次窗口，但未确认目标窗格；窗格可能已关闭或移至其他标签页。";return;}
            }
            else{TerminalWindowFinder.Focus(handle);ProgressText.Text="已找到批次窗口，当前记录没有可核对的窗格编号，请手动选择窗格。";return;}
        }
        ProgressText.Text=TerminalWindowFinder.Focus(handle)?"已定位并切到对应终端。":"已找到对应终端，但 Windows 未允许切到前台，请点击任务栏。";
    }

    private static bool UsesExternalWindowOnlyReference(TerminalPaneReference? reference,LaunchItem plan) =>
        reference is {FocusWindowOnly:true}&&reference.AttemptId==plan.Id&&reference.BatchId==plan.BatchId
        &&string.Equals(reference.PlanDigest,Store.Digest(plan),StringComparison.Ordinal);
}

internal static class TerminalWindowFinder
{
    public static IntPtr Find(IReadOnlyList<string> titles)
    {
        var found=IntPtr.Zero;var count=0;
        _ = EnumWindows((handle,_) =>
        {
            if(!IsWindowVisible(handle))return true;
            var length=GetWindowTextLength(handle);
            if(length==0)return true;
            var text=new StringBuilder(length+1);
            _ = GetWindowText(handle,text,text.Capacity);
            var title=text.ToString();
            foreach(var expected in titles)
                if(string.Equals(title,expected,StringComparison.Ordinal)&&IsTerminalProcess(handle)){found=handle;count++;break;}
            return true;
        },IntPtr.Zero);
        return count==1?found:IntPtr.Zero;
    }

    public static bool Focus(IntPtr handle)
    {
        if(IsIconic(handle))_ = ShowWindow(handle,9); // SW_RESTORE also unmaximizes; use it only for a minimized window.
        return SetForegroundWindow(handle)&&GetForegroundWindow()==handle;
    }

    private static bool IsTerminalProcess(IntPtr handle)
    {
        try
        {
            _ = GetWindowThreadProcessId(handle,out var pid);
            using var process=Process.GetProcessById((int)pid);
            return process.ProcessName.StartsWith("WindowsTerminal",StringComparison.OrdinalIgnoreCase);
        }
        catch(ArgumentException){return false;} // The window's process exited between enumeration and query.
        catch(InvalidOperationException){return false;}
    }

    private delegate bool EnumWindowsProc(IntPtr handle,IntPtr parameter);
    [DllImport("user32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool EnumWindows(EnumWindowsProc callback,IntPtr parameter);
    [DllImport("user32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]private static extern int GetWindowTextLength(IntPtr handle);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]private static extern int GetWindowText(IntPtr handle,StringBuilder text,int capacity);
    [DllImport("user32.dll")]private static extern uint GetWindowThreadProcessId(IntPtr handle,out uint processId);
    [DllImport("user32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool ShowWindow(IntPtr handle,int command);
    [DllImport("user32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")]private static extern IntPtr GetForegroundWindow();
}
