using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

// 本机内存看板与历史工作目录的只读 Git 改动审阅。
public partial class MainWindow
{
    private readonly DispatcherTimer memoryTimer=new(){Interval=TimeSpan.FromSeconds(5)};
    private bool memoryBoardStarted;
    private Process? memoryProcess;
    // ---- F2 本机内存看板 ----
    internal void StartMemoryBoard()
    {
        if(memoryBoardStarted)return;memoryBoardStarted=true;
        memoryTimer.Tick+=(_,_)=>UpdateMemoryBoard();
        Closed+=(_,_)=>{memoryTimer.Stop();memoryProcess?.Dispose();memoryProcess=null;};
        MemoryBoardText.ToolTip="每 5 秒刷新：本程序=启动器进程工作集 / 专用内存；系统可用=本机空闲物理内存。";
        UpdateMemoryBoard();memoryTimer.Start();
    }
    private void UpdateMemoryBoard()
    {
        try
        {
            memoryProcess??=Process.GetCurrentProcess();memoryProcess.Refresh();
            var memory=new Native.MemoryStatus{Length=(uint)Marshal.SizeOf<Native.MemoryStatus>()};
            var available=Native.GlobalMemoryStatusEx(ref memory)?(long)(memory.AvailablePhysical/1024/1024):-1;
            MemoryBoardText.Text=$"内存：本程序 {memoryProcess.WorkingSet64/1024/1024} MB · 专用 {memoryProcess.PrivateMemorySize64/1024/1024} MB · 系统可用 {(available<0?"未知":available+" MB")}";
        }
        catch(Exception e)when(e is not OutOfMemoryException){MemoryBoardText.Text="内存：读取失败";}
    }

    // ---- F1 工作区改动查看 ----
    private sealed record ChangeWorkspace(string Path,string Label,string? WorkspaceKey=null,Guid? AttemptId=null,DateTimeOffset At=default);
    private ChangeWorkspace[] ChangeWorkspaces(Slot slot,IEnumerable<ControlEntry>? entries,TaskBook? book=null,IReadOnlyList<TaskHistoryArchive>? archives=null,IEnumerable<TaskHistoryItem>? historyItems=null)
    {
        var taskIds=(book?.Tasks??[]).Concat((archives??[]).SelectMany(archive=>archive.Tasks))
            .Where(task=>task.QuickLaunch?.SlotId==slot.Id).Select(task=>task.Id).ToHashSet();
        var runs=(book?.Attempts??[]).Concat((archives??[]).SelectMany(archive=>archive.Attempts))
            .Where(run=>run.SourceSlotId==slot.Id||taskIds.Contains(run.TaskId)).DistinctBy(run=>run.AttemptId).ToDictionary(run=>run.AttemptId);
        var attempts=new List<ChangeWorkspace>();
        foreach(var entry in (entries??[]).Where(entry=>entry.Plan.Kind=="agent"&&(entry.Plan.SourceSlotId==slot.Id||entry.Plan.SourceSlotId is {} taskId&&taskIds.Contains(taskId)||runs.ContainsKey(entry.Plan.Id))))
        {
            if(entry.Digest!=Store.Digest(entry.Plan)||runs.TryGetValue(entry.Plan.Id,out var linked)&&!AttemptIdentity.Matches(linked,entry))
                throw new InvalidDataException("尝试与保留的工作目录身份不一致，已停止查看改动。");
            attempts.Add(new(entry.Plan.Cwd,$"{entry.Created.ToLocalTime():MM-dd HH:mm} · {entry.Plan.Name} · {entry.Plan.Cwd}",entry.Plan.Workspace.Key,entry.Plan.Id,entry.Created));
        }
        foreach(var run in runs.Values.Where(run=>attempts.All(item=>item.AttemptId!=run.AttemptId)&&!string.IsNullOrWhiteSpace(run.WorkspacePath)&&!string.IsNullOrWhiteSpace(run.WorkspaceKey)))
            attempts.Add(new(run.WorkspacePath,$"{run.At.ToLocalTime():MM-dd HH:mm} · 任务尝试 {run.AttemptId.ToString("N")[..8]} · {run.WorkspacePath}",run.WorkspaceKey,run.AttemptId,run.At));
        var known=runs.Count>0||(historyItems??[]).Any(item=>item.TaskId==slot.Id||item.TaskId is {} id&&taskIds.Contains(id));
        if(attempts.Count==0&&known)throw new IOException("已有历史尝试，但无法核对它的实际工作目录。请从任务历史与诊断核对保留记录；不会改为查看源项目。");
        var configured=string.IsNullOrWhiteSpace(slot.Directory)?config.Draft.Project:slot.Directory;
        if(attempts.Count==0)attempts.Add(new(configured,"当前配置目录 · "+configured));
        return attempts.OrderByDescending(item=>item.At).DistinctBy(item=>item.Path,StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private ChangeWorkspace[] LoadChangeWorkspaces(Slot slot,IEnumerable<ControlEntry>? currentEntries)
    {
        // HistoryReader caps outcome-directory inspection at 10000; this runs only for an explicit review request.
        var history=TaskHistoryReader.Load(taskStore,null);
        if(history.Book is null)throw new IOException("任务历史不可读取，无法核对运行目录。"+history.Notice);
        var archives=taskStore.ReadHistoryArchives(history.Book);
        var ledger=TaskRecoveryReader.ReadLedger();
        var taskIds=history.Book.Tasks.Concat(archives.SelectMany(archive=>archive.Tasks)).Where(task=>task.QuickLaunch?.SlotId==slot.Id).Select(task=>task.Id).ToHashSet();
        var runIds=history.Book.Attempts.Concat(archives.SelectMany(archive=>archive.Attempts)).Where(run=>run.SourceSlotId==slot.Id||taskIds.Contains(run.TaskId)).Select(run=>run.AttemptId).ToHashSet();
        var entries=(currentEntries??[]).Concat(ledger?.Entries??[]).ToList();
        foreach(var item in history.Items.Where(item=>item.TaskId==slot.Id||item.TaskId is {} id&&taskIds.Contains(id)||runIds.Contains(item.AttemptId)))
        {
            if(entries.Any(entry=>entry.Plan.Id==item.AttemptId))continue;
            var archived=item.ArchivedEvidence??TaskRecoveryReader.ReadAttempt(item.AttemptId,ledger);
            if(archived is not null)entries.Add(archived);
        }
        var choices=ChangeWorkspaces(slot,entries.DistinctBy(entry=>entry.Plan.Id),history.Book,archives,history.Items);
        if(choices.All(choice=>choice.AttemptId is null)&&history.Notice.Length>0)throw new IOException("历史检查未完成，无法确认此项从未启动；请先核对历史与诊断。"+history.Notice);
        return choices;
    }
    internal async Task ShowSlotChangesAsync(Guid slotId)
    {
        var slot=config.Draft.Slots.FirstOrDefault(s=>s.Id==slotId);
        if(slot==null){ErrorText.Text="查看改动失败：该配置项已不存在，请重新打开菜单。";return;}
        var entries=status?.Entries??[];
        ChangeWorkspace[] choices;
        try{choices=await Task.Run(()=>LoadChangeWorkspaces(slot,entries));}
        catch(Exception e)when(e is IOException or System.Text.Json.JsonException or InvalidDataException or UnauthorizedAccessException){ErrorText.Text="历史目录读取未完成："+e.Message;return;}
        var selected=choices[0];
        if(choices.Length>1)
        {
            var pick=new FormWindow(this,"选择要查看的运行目录",[("directory","运行目录",selected.Path,false)],"同一 Agent 有多个运行目录，请选择对应尝试；不会把源项目当成独立工作目录。",choices:new(){["directory"]=choices.Select(item=>(item.Path,item.Label)).ToArray()});
            if(pick.ShowDialog()!=true)return;selected=choices.Single(item=>item.Path==pick.Values["directory"]);
        }
        if(selected.WorkspaceKey is {} expectedKey)
        {
            var currentKey=await Task.Run(()=>Directory.Exists(selected.Path)?PhysicalDirectory.Workspace(selected.Path).Key:null);
            if(currentKey is null){ErrorText.Text="查看改动失败：工作目录不存在或尚未创建："+selected.Path;return;}
            if(currentKey!=expectedKey){ErrorText.Text="查看改动失败：运行目录的物理身份已改变，请从历史与诊断核对原尝试。";return;}
        }
        var host=RemoteHostForSlot(slot);
        var note=host!=null
            ?$"此项绑定 VPS「{host.Name}」。{LaunchSurface.ChangesAreLocalGit}"
            :null;
        await ShowDirectoryChangesAsync(slot.DisplayName,selected.Path,note);
    }

    internal async Task ShowDirectoryChangesAsync(string title,string directory,string? note=null)
    {
        var changes=await Task.Run(()=>WorkspaceInsights.ReadChanges(directory));
        if(!changes.Ok){ErrorText.Text="查看改动失败："+changes.Error;return;}
        const int maxRows=400;
        note??="只读核对本机工作目录的改动（git status --porcelain=v1 -b），不修改任何内容。";
        // B1 逐文件审阅：左侧文件列表，右侧只读等宽 diff。单文件 400 行（ReadDiffAsync）、本次查看累计 2000 行截断并提示。
        var window=new Window{Owner=this,Title="查看改动 · "+title,Width=Math.Min(980,SystemParameters.WorkArea.Width-32),Height=Math.Min(700,SystemParameters.WorkArea.Height-32),WindowStartupLocation=WindowStartupLocation.CenterOwner,Style=(Style)Application.Current.Resources[typeof(Window)]};
        var root=new DockPanel{Margin=new(24)};
        var footer=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new(0,16,0,0)};DockPanel.SetDock(footer,Dock.Bottom);
        var close=new Button{Content="关闭",IsCancel=true,IsDefault=true,MinWidth=88};footer.Children.Add(close);root.Children.Add(footer);
        var header=new StackPanel{Margin=new(0,0,0,12)};DockPanel.SetDock(header,Dock.Top);
        header.Children.Add(new TextBlock{Text=note,TextWrapping=TextWrapping.Wrap,Foreground=(Brush)FindResource("Muted")});
        header.Children.Add(new TextBlock{Text="本机工作目录："+directory+" · 分支（git status -b）："+changes.Branch,TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,0)});
        root.Children.Add(header);
        var grid=new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(300)});
        grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        var list=new ListBox{Margin=new(0,0,12,0)};AutomationProperties.SetName(list,"改动文件列表");
        var diffBox=new TextBox{IsReadOnly=true,FontFamily=new FontFamily("Consolas"),TextWrapping=TextWrapping.NoWrap,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Text=changes.Entries.Length==0?"工作区干净，没有未提交改动。":"选择左侧文件查看只读 diff（单文件 400 行、本次查看累计 2000 行，超出截断并提示）。"};
        AutomationProperties.SetName(diffBox,"文件 diff");
        foreach(var line in changes.Entries.Take(maxRows))list.Items.Add(new ListBoxItem{Content=DescribeChange(line),Tag=WorkspaceInsights.ChangePath(line)});
        if(changes.Entries.Length>maxRows)list.Items.Add(new ListBoxItem{Content=$"…（其余 {changes.Entries.Length-maxRows} 项未显示，请在终端运行 git status 查看）",IsEnabled=false});
        Grid.SetColumn(list,0);Grid.SetColumn(diffBox,1);grid.Children.Add(list);grid.Children.Add(diffBox);
        root.Children.Add(grid);window.Content=root;UiScale.Apply(window);
        var shownLines=0;const int totalCap=2000;CancellationTokenSource? pendingDiff=null;
        window.Closed+=(_,_)=>pendingDiff?.Cancel();
        list.SelectionChanged+=async(_,_)=>{
            pendingDiff?.Cancel();
            if(list.SelectedItem is not ListBoxItem{Tag:string file}||file.Length==0)return;
            if(shownLines>=totalCap){diffBox.Text="本次查看累计已达 2000 行上限，不再加载更多 diff；请重新打开对话框或在终端运行 git diff 查看。";return;}
            using var request=new CancellationTokenSource();
            pendingDiff=request;diffBox.Text="正在读取 diff…";
            try
            {
                var diff=await Task.Run(()=>WorkspaceInsights.ReadDiffAsync(directory,file,request.Token),request.Token);
                if(request.IsCancellationRequested)return;
                var text=diff.Ok?diff.Text:"读取 diff 失败："+diff.Error;
                var (bounded,capped)=WorkspaceInsights.TruncateLines(text,totalCap-shownLines);
                diffBox.Text=capped?bounded+"\n…（本次查看累计已达 2000 行上限，其余内容未显示；请在终端运行 git diff 查看）":bounded;
                shownLines+=CountLines(diffBox.Text);
            }
            catch(OperationCanceledException)when(request.IsCancellationRequested){}
            catch(Exception e)when(e is not OutOfMemoryException){if(!request.IsCancellationRequested)diffBox.Text="读取 diff 失败："+e.Message;}
            finally{if(ReferenceEquals(pendingDiff,request))pendingDiff=null;}
        };
        window.ShowDialog();
    }
    private static int CountLines(string text){var lines=text.Replace("\r\n","\n").Split('\n');return lines.Length>0&&lines[^1].Length==0?lines.Length-1:lines.Length;}
    // porcelain v1 行：XY<空格>路径；X=暂存区状态，Y=工作区状态。
    private static string DescribeChange(string line)
    {
        if(line.Length<4)return line;
        var code=line[..2];var path=line[3..];
        if(code=="??")return "[新增·未跟踪] "+path;
        if(code is "AA" or "DD" or "UU"||code.Contains('U'))return "[冲突] "+path;
        if(code.Contains('D'))return "[删除] "+path;
        if(code.Contains('R'))return "[重命名] "+path;
        if(code.Contains('C'))return "[复制] "+path;
        if(code.Contains('A'))return "[新增] "+path;
        if(code.Contains('M'))return "[修改] "+path;
        return "[变更] "+path;
    }

}
