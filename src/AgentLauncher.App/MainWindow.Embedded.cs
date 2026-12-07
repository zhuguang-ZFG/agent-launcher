using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private sealed class PaneView
    {
        public required TabItem Tab;
        public required TerminalCard Card;
        public required TextBlock Status;
        public required Border Toolbar;
        public Action<ItemsControl> AddTerminalCommands = _ => { };
        public FrameworkElement ConnectingHint=new Border{Visibility=Visibility.Collapsed};
        public Button Reconnect=new();
        public Action RefreshChrome = () => { };
        public readonly CancellationTokenSource Stop=new();
        public TerminalPipeClient? Client;
        public bool ReceivedSnapshot;
        public int PendingBytes;
        public bool Finished;
    }

    private readonly Dictionary<Guid,PaneView> embeddedViews=[];

    private Task<string> ResolveLaunchTerminalAsync(CancellationToken ct=default)
    {
        if(config.EmbeddedTerminal)return Task.FromResult("");
        var terminalPath=config.TerminalPath;
        return Task.Run(()=>Commands.Terminal(terminalPath),ct);
    }

    private async Task SubmitPanesAsync(string terminal,IReadOnlyList<LaunchItem> plans,string layout,CancellationToken ct=default,bool reattach=false,WorkbenchPaneView? replace=null,ICollection<LaunchItem>? submitted=null)
    {
        foreach(var plan in plans)ExecutionSupport.RequireLocal(plan);
        var opened=new List<LaunchItem>();
        try
        {
            if(terminal.Length>0)
            {
                try
                {
                    await Task.Run(()=>
                    {
                        ct.ThrowIfCancellationRequested();
                        if(reattach)Commands.SubmitReattachPane(terminal,plans.Single());
                        else Commands.SubmitTerminal(terminal,plans,layout,ct);
                    },ct);
                    if(reattach)foreach(var plan in plans)RemoveEmbedded(plan.Id);
                    opened.AddRange(plans);
                }
                catch
                {
                    // terminal.json is written before submission. Only a Worker's one-shot claim
                    // proves a new pane arrived; old reattach claims cannot prove a new shell opened.
                    if(!reattach)opened.AddRange(await Task.Run(()=>plans.Where(plan=>File.Exists(Store.FilePath(Path.Combine("attempts",plan.Id.ToString("N"),"claim")))).ToArray()));
                    throw;
                }
                return;
            }
            foreach(var plan in plans)
            {
                ct.ThrowIfCancellationRequested();
                var start=new ProcessStartInfo(Store.WorkerPath){UseShellExecute=false,CreateNoWindow=true};
                start.ArgumentList.Add("terminal-host");start.ArgumentList.Add(plan.Id.ToString());start.ArgumentList.Add(reattach?"reattach":"start");
                using var host=Process.Start(start)??throw new IOException("无法打开应用内终端。");
                if(reattach&&File.Exists(Store.FilePath(Path.Combine("attempts",plan.Id.ToString("N"),"terminal.json"))))
                    await ConfirmEmbeddedHostAndClearExternalReferenceAsync(plan,host,ct);
                if(reattach&&embeddedViews.ContainsKey(plan.Id))RemoveEmbedded(plan.Id);
                OpenEmbeddedForSubmit(plan,replace);
                opened.Add(plan);
            }
        }
        finally
        {
            if(submitted is not null)foreach(var plan in opened)submitted.Add(plan);
            if(terminal.Length>0)PresentExternalPlans(opened);
            else PresentSubmittedPanes(opened,replace);
        }
    }

    private void OpenEmbeddedForSubmit(LaunchItem plan,WorkbenchPaneView? replace,bool connect=true) =>
        OpenEmbedded(plan,connect,attachPane:replace is null);

    private void PresentSubmittedPanes(IReadOnlyList<LaunchItem> opened,WorkbenchPaneView? replace)
    {
        if(opened.Count<1)return;
        if(replace is not null)ReplaceWorkbenchPane(replace,opened[0]);
        else PresentStartedPlans(opened);
    }

    private sealed record EmbeddedMarker(int Pid,long ProcessTime);

    private static async Task ConfirmEmbeddedHostAndClearExternalReferenceAsync(LaunchItem plan,Process host,CancellationToken ct)
    {
        var expected=new EmbeddedMarker(host.Id,host.StartTime.ToUniversalTime().ToFileTimeUtc());
        var marker=Store.FilePath(Path.Combine("attempts",plan.Id.ToString("N"),"embedded.json"));
        var deadline=Stopwatch.StartNew();
        while(deadline.Elapsed<TimeSpan.FromSeconds(3))
        {
            ct.ThrowIfCancellationRequested();
            if(host.HasExited)throw new IOException("新嵌入终端在确认前已结束，原外部终端记录保留。");
            var recorded=await Task.Run(()=>Store.Read<EmbeddedMarker>(marker),ct);
            if(recorded==expected&&!host.HasExited)
            {
                File.Delete(Store.FilePath(Path.Combine("attempts",plan.Id.ToString("N"),"terminal.json")));
                return;
            }
            await Task.Delay(50,ct);
        }
        throw new IOException("新嵌入终端可能已经创建，但宿主身份尚未确认；原外部终端记录保留，请核对后再操作。");
    }

    private async Task<bool> TryShowEmbeddedAsync(LaunchItem plan)
    {
        if(!embeddedViews.ContainsKey(plan.Id))
        {
            var marker=Store.FilePath(Path.Combine("attempts",plan.Id.ToString("N"),"embedded.json"));
            if(!await Task.Run(()=>EmbeddedHostAlive(marker)))return false;
        }
        if(windowMode==MainWindowMode.StartPage)EnterWorkbench([plan]);
        else{showingManagement=false;ApplyWindowMode();OpenEmbedded(plan);AttachWorkbenchPane(plan);RelayoutWorkbench();UpdateWorkbenchChrome();}
        return true;
    }
    // 重新打开必须核对记录的宿主仍在：只看文件存在会把已死或已崩溃的会话当成可重开；PID 复用不算存活，启动时间（FILETIME UTC）必须一致。启动时间读不出时保持可重开，方向与 Worker 的 ProcessAlive 相同。
    private static bool EmbeddedHostAlive(string marker)
    {
        try
        {
            var recorded=Store.Read<EmbeddedMarker>(marker);
            if(recorded is not{Pid:>0,ProcessTime:>0})return false;
            using var process=Process.GetProcessById(recorded.Pid);
            return !process.HasExited&&process.StartTime.ToUniversalTime().ToFileTimeUtc()==recorded.ProcessTime;
        }
        catch(ArgumentException){return false;}
        catch(Exception e)when(e is InvalidOperationException or System.ComponentModel.Win32Exception){return true;}
        catch{return false;}
    }

    private void OpenEmbedded(LaunchItem plan,bool connect=true,bool attachPane=true)
    {
        EmbeddedPanel.Visibility=ShowTerminalsButton.Visibility=Visibility.Collapsed;
        if(embeddedViews.TryGetValue(plan.Id,out var existing))
        {
            if(attachPane&&windowMode==MainWindowMode.Workbench){AttachWorkbenchPane(plan);RelayoutWorkbench();}
            existing.Card.Focus();
            if(connect&&existing.Finished)_=ConnectEmbeddedAsync(plan,existing);
            return;
        }
        var card=new TerminalCard{HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Stretch};
        card.SetTheme(config.TerminalTheme);
        AutomationProperties.SetName(card,plan.Name+" 终端");
        var workingDirectory = plan.RemoteExecution is { } remote
            ? $"{remote.Host} · {remote.RemoteWorkingDirectory}" : plan.Cwd;
        var statusText=new TextBlock{Text=workingDirectory,FontSize=11.5,VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.NoWrap,TextTrimming=TextTrimming.CharacterEllipsis};
        statusText.SetBinding(ToolTipProperty,new System.Windows.Data.Binding(nameof(TextBlock.Text)){Source=statusText});
        statusText.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
        var footer = new DockPanel();
        var modeText = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.NoWrap, TextAlignment = TextAlignment.Center };
        var modeBadge = new Border
        {
            Child = modeText, Style = (Style)FindResource("StatusPill"), MinWidth = 48,
            Padding = new Thickness(5, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
        };
        var viewportDetails = new TextBlock
        {
            FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0),
            MaxWidth = 148, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis
        };
        viewportDetails.SetBinding(ToolTipProperty, new System.Windows.Data.Binding(nameof(TextBlock.Text)) { Source = viewportDetails });
        viewportDetails.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(viewportDetails, Dock.Right);
        DockPanel.SetDock(modeBadge, Dock.Left);
        footer.Children.Add(modeBadge);
        footer.Children.Add(viewportDetails);
        footer.Children.Add(statusText);
        var statusBar=new Border{BorderThickness=new Thickness(0,1,0,0),Padding=new Thickness(9,3,9,3),Child=footer};
        statusBar.SetResourceReference(Border.BackgroundProperty,"HeaderSurface");
        statusBar.SetResourceReference(Border.BorderBrushProperty,"SubtleLine");
        var dock=new DockPanel();dock.SetResourceReference(DockPanel.BackgroundProperty,"Surface");DockPanel.SetDock(statusBar,Dock.Bottom);dock.Children.Add(statusBar);
        var tab=new TabItem{Header=plan.Name,ToolTip=plan.RemoteExecution?.Host??plan.Cwd,Content=dock,Tag=plan.Id};
        tab.SetResourceReference(TabItem.ForegroundProperty,"Ink");
        tab.SetResourceReference(TabItem.BackgroundProperty,"RailSurface");
        var toolbar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var toolbarChrome=new Border{BorderThickness=new Thickness(0,0,0,1),Padding=new Thickness(7,2,8,2),Child=toolbar};
        var view=new PaneView{Tab=tab,Card=card,Status=statusText,Toolbar=toolbarChrome};
        toolbarChrome.SetResourceReference(Border.BackgroundProperty,"HeaderSurface");
        toolbarChrome.SetResourceReference(Border.BorderBrushProperty,"SubtleLine");
        DockPanel.SetDock(toolbarChrome,Dock.Top);dock.Children.Add(toolbarChrome);
        Button Tool(string title, string help, Action action, string? symbol = null)
        {
            var button = new Button
            {
                Content = symbol ?? title, ToolTip = help, Style = (Style)FindResource("ToolbarButton"),
                MinHeight = 26, Margin = new Thickness(0, 1, 3, 1), Padding = new Thickness(7, 2, 7, 2)
            };
            AutomationProperties.SetName(button, title);
            button.Click += (_, _) => action();
            return button;
        }
        void ToolGroup(params Button[] buttons)
        {
            var group = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 5, 0) };
            foreach (var button in buttons)
            {
                button.Background = System.Windows.Media.Brushes.Transparent;
                button.BorderBrush = System.Windows.Media.Brushes.Transparent;
                group.Children.Add(button);
            }
            toolbar.Children.Add(group);
        }
        var searchPanel = new StackPanel();
        var searchBar = new DockPanel();
        var searchChrome=new Border{Visibility=Visibility.Collapsed,BorderThickness=new Thickness(0,0,0,1),Padding=new Thickness(8,4,8,4),Child=searchPanel};
        searchChrome.SetResourceReference(Border.BackgroundProperty,"HeaderSurface");
        searchChrome.SetResourceReference(Border.BorderBrushProperty,"SubtleLine");
        DockPanel.SetDock(searchChrome,Dock.Top);dock.Children.Add(searchChrome);
        searchPanel.Children.Add(searchBar);
        var searchBox = new TextBox
        {
            MaxLength = 256, MinWidth = 0, MinHeight = 28, Padding = new Thickness(7, 3, 7, 3),
            FontSize = 12, ToolTip = "搜索保留的输出（最多 2000 行 / 2 MiB）"
        };
        AutomationProperties.SetName(searchBox, "搜索终端输出");
        var searchStatus = new TextBlock
        {
            FontSize = 11.5, Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis
        };
        AutomationProperties.SetAutomationId(searchStatus, "TerminalSearchStatus");
        AutomationProperties.SetLiveSetting(searchStatus, AutomationLiveSetting.Polite);
        searchStatus.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        searchPanel.Children.Add(searchStatus);
        void CloseSearch() { searchChrome.Visibility = Visibility.Collapsed; card.Focus(); }
        void Find(bool backward)
        {
            if (view.Client is not null && card.Applied is not null) card.Find(searchBox.Text, backward);
        }
        var previousMatch = Tool("上一处", "上一处匹配 · Shift+Enter", () => Find(true), "↑");
        var nextMatch = Tool("下一处", "下一处匹配 · Enter", () => Find(false), "↓");
        var closeSearch = Tool("关闭搜索", "关闭搜索 · Esc", CloseSearch, "×");
        var searchActions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(5, 0, 0, 0) };
        searchActions.Children.Add(previousMatch);
        searchActions.Children.Add(nextMatch);
        searchActions.Children.Add(closeSearch);
        DockPanel.SetDock(searchActions, Dock.Right);
        searchBar.Children.Add(searchActions);
        searchBar.Children.Add(searchBox);
        KeyboardNavigation.SetTabIndex(searchBox, 0);
        KeyboardNavigation.SetTabIndex(previousMatch, 1);
        KeyboardNavigation.SetTabIndex(nextMatch, 2);
        KeyboardNavigation.SetTabIndex(closeSearch, 3);
        void RefreshSearch()
        {
            if (searchChrome.Visibility != Visibility.Visible) return;
            var canSearch = view.Client is not null && card.Applied is not null;
            previousMatch.IsEnabled = nextMatch.IsEnabled = canSearch && !string.IsNullOrWhiteSpace(searchBox.Text);
            var feedback = canSearch ? card.SearchFeedback(searchBox.Text) ?? "输入关键词 · Enter 下一处 · Shift+Enter 上一处"
                : "连接终端后可搜索输出";
            if (searchStatus.Text != feedback) searchStatus.Text = feedback;
        }
        searchBox.TextChanged += (_, _) => RefreshSearch();
        searchChrome.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; CloseSearch(); }
            else if (e.Key == Key.Enter && searchBox.IsKeyboardFocused)
            { e.Handled = true; Find(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)); }
        };
        void Search()
        {
            searchChrome.Visibility = Visibility.Visible;
            RefreshSearch();
            searchBox.Focus();
            searchBox.SelectAll();
        }
        void Copy()
        {
            try{if(card.HasSelection){Clipboard.SetText(card.SelectionText);statusText.Text="已复制所选输出。";}else statusText.Text="拖动、双击选词或三击选行后，按 Ctrl+C / Ctrl+Insert 或直接右键复制。";}
            catch(System.Runtime.InteropServices.COMException){statusText.Text="剪贴板忙，请重试。";}
        }
        void Paste() => _ = PasteClipboardAsync(view);
        void SelectAll()
        {
            card.SelectAll();
            statusText.Text=card.HasSelection?"已全选当前屏输出，按 Ctrl+C 或右键复制。":"当前屏暂无可复制内容。";
            card.Focus();
        }
        if (!IsRemotePlan(plan)) card.ResolveLocalPath = candidate => ResolveTerminalPath(PaneWorkingDirectory(plan), candidate);
        card.OpenLinkRequested += async link => await GuardAsync(() => OpenTerminalLinkAsync(link));
        void OpenFolder()
        {
            if(string.IsNullOrWhiteSpace(plan.Cwd)||!Directory.Exists(plan.Cwd)){statusText.Text="工作目录不存在："+plan.Cwd;return;}
            try{Process.Start(new ProcessStartInfo("explorer.exe",plan.Cwd){UseShellExecute=true});}
            catch(Exception ex)when(ex is not OutOfMemoryException){statusText.Text="无法打开目录："+ex.Message;}
        }
        ToolGroup(
            Tool("复制", "选区后 Ctrl+C / Ctrl+Insert / 右键复制；无选区时 Ctrl+C 发送中断", Copy),
            Tool("粘贴", "Ctrl+V / Ctrl+Shift+V / Shift+Insert / 无选区右键粘贴", Paste));
        ToolGroup(Tool("搜索", "Ctrl+F 搜索保留的终端输出", Search));
        void Reconnect() => OpenEmbedded(plan);
        view.Reconnect = Tool("重新连接", "重新连接已有终端会话", Reconnect);
        view.Reconnect.IsEnabled = false;
        ToolGroup(Tool("回到最新", "Esc 返回最新输出 · Shift+PageUp/PageDown 回看",
            () => { card.ReturnToLive(); card.Focus(); }), view.Reconnect);
        var connectingText=new TextBlock{Text="正在连接…",FontSize=13,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
        connectingText.SetBinding(TextBlock.ForegroundProperty,new System.Windows.Data.Binding(nameof(TerminalCard.Foreground)){Source=card});
        var connectingHint=new Border{Child=connectingText,Visibility=Visibility.Collapsed,IsHitTestVisible=false,HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Stretch};
        view.ConnectingHint=connectingHint;
        AutomationProperties.SetName(connectingHint,plan.Name+" 连接中");
        var stage=new Grid();
        stage.SetBinding(Grid.BackgroundProperty,new System.Windows.Data.Binding(nameof(TerminalCard.Background)){Source=card});
        var terminalInset=new Border{Padding=new Thickness(10,8,10,8),Child=card};
        AutomationProperties.SetAutomationId(terminalInset,"TerminalInset");
        stage.Children.Add(terminalInset);stage.Children.Add(connectingHint);
        var scroll = new ScrollBar
        {
            Orientation = Orientation.Vertical, Width = 14, Minimum = 0, SmallChange = 3,
            ToolTip = "拖动滚动条或在终端上滚轮回看 · TUI 鼠标模式下使用 Shift+滚轮"
        };
        AutomationProperties.SetName(scroll, "终端历史记录");
        DockPanel.SetDock(scroll,Dock.Right);dock.Children.Add(scroll);dock.Children.Add(stage);
        var updatingScroll=false;
        view.RefreshChrome = () =>
        {
            var (mode, surface, foreground) = connectingHint.Visibility == Visibility.Visible
                ? ("连接中", "StatusWaitBg", "StatusWaitInk")
                : card.Applied?.ExitCode is not null ? ("已结束", "StatusOffBg", "Ink")
                : view.Finished ? ("已断开", "WarningSurface", "ErrorInk")
                : card.Applied is null ? ("待连接", "StatusOffBg", "Ink")
                : card.IsReadingHistory ? ("回看", "Selected", "Ink")
                : ("实时", "StatusOkBg", "StatusOkInk");
            if (modeText.Text != mode)
            {
                modeText.Text = mode;
                modeText.SetResourceReference(TextBlock.ForegroundProperty, foreground);
                modeBadge.SetResourceReference(Border.BackgroundProperty, surface);
            }
            var details = card.ZoomPercent != 100 ? $"{card.ZoomPercent}%" : "";
            var historyInfo = card.FirstLine > 0 ? $"已截断 {card.FirstLine} 行"
                : view.Client is not null && card.HistoryLines > 0 && card.ShouldForwardMouseToPty(ModifierKeys.None)
                    ? "Shift+滚轮回看" : "";
            if (historyInfo.Length > 0) details = details.Length > 0 ? $"{details} · {historyInfo}" : historyInfo;
            if (viewportDetails.Text != details) viewportDetails.Text = details;
            viewportDetails.Visibility = details.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            scroll.IsEnabled = view.Client is not null && card.HistoryLines > 0;
            RefreshSearch();
        };
        view.RefreshChrome();
        card.ViewportChanged+=()=>
        {
            updatingScroll=true;scroll.Maximum=card.HistoryLines;scroll.ViewportSize=card.Applied?.Rows??4;scroll.LargeChange=scroll.ViewportSize;
            scroll.Value=Math.Clamp(card.TopLine-card.FirstLine,0,card.HistoryLines);updatingScroll=false;
            view.RefreshChrome();
        };
        scroll.ValueChanged+=(_,_)=>{if(!updatingScroll)card.ScrollTo(card.FirstLine+(int)scroll.Value);};
        card.CopyRequested+=Copy;card.PasteRequested+=Paste;card.SearchRequested+=Search;
        card.FilesDropped+=async paths=>await PastePathsAsync(view,paths,"已填入拖入的路径，按回车发送。");
        card.NavigateTab+=direction=>{if(EmbeddedTabs.Items.Count>0)EmbeddedTabs.SelectedIndex=(EmbeddedTabs.SelectedIndex+direction+EmbeddedTabs.Items.Count)%EmbeddedTabs.Items.Count;};
        var menu=new ContextMenu();
        var openLinkItem=new MenuItem{Header="在浏览器打开链接",Visibility=Visibility.Collapsed};
        openLinkItem.Click+=async(_,_)=>{if(openLinkItem.Tag is TerminalLinkHit link)await GuardAsync(()=>OpenTerminalLinkAsync(link));};
        menu.Items.Add(openLinkItem);
        var contextCommands=new List<(string Label,Action Run)>{("复制所选输出",Copy),("粘贴",Paste),("全选当前屏",SelectAll),("清屏 (Ctrl+L)",()=>{card.ClearScreen();card.Focus();}),("搜索输出",Search),("回到最新",card.ReturnToLive)};
        void AddTerminalCommands(ItemsControl target)
        {
            foreach (var command in contextCommands)
            {
                var item = new MenuItem { Header = command.Label };
                item.Click += (_, _) => command.Run();
                target.Items.Add(item);
            }
            var reconnect = new MenuItem { Header = "重新连接" };
            reconnect.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(IsEnabled)) { Source = view.Reconnect });
            reconnect.Click += (_, _) => Reconnect();
            target.Items.Add(reconnect);
        }
        view.AddTerminalCommands = AddTerminalCommands;
        AddTerminalCommands(menu);
        if (plan.RemoteExecution is null)
        {
            var openFolder = new MenuItem { Header = "打开工作目录" };
            openFolder.Click += (_, _) => OpenFolder();
            menu.Items.Add(openFolder);
        }
        var exportItem = TranscriptMenuItem(plan.Id);
        menu.Items.Add(exportItem);
        menu.Opened+=(_,_)=>
        {
            exportItem.IsEnabled = card.Applied is not null;
            if(card.HoveredLink is {} link){openLinkItem.Tag=link;openLinkItem.Header="打开链接："+(link.Target.Length>42?link.Target[..42]+"…":link.Target);openLinkItem.Visibility=Visibility.Visible;}
            else{openLinkItem.Tag=null;openLinkItem.Visibility=Visibility.Collapsed;}
        };
        card.ContextMenu=menu;
        embeddedViews.Add(plan.Id,view);
        EmbeddedTabs.Items.Add(tab);EmbeddedTabs.SelectedItem=tab;
        card.Input+=async bytes=>{await WritePaneInputAsync(view,bytes);};
        TerminalReadRequest? pendingRead=null;
        var reading=false;
        card.ReadRequested+=async request=>
        {
            pendingRead=request;if(reading)return;reading=true;
            try
            {
                while(pendingRead is {} next)
                {
                    pendingRead=null;if(view.Client is not {} client)break;
                    await client.SendReadAsync(next,view.Stop.Token);
                }
            }
            catch(Exception e)when(e is IOException or OperationCanceledException or ObjectDisposedException){statusText.Text="读取历史失败，请重新连接。";view.Client?.Dispose();}
            finally{reading=false;}
        };
        var resize=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(120)};
        resize.Tick+=async(_,_)=>{resize.Stop();await ResizeEmbeddedAsync(view);};
        void QueueResize()
        {
            if (view.Finished || view.Stop.IsCancellationRequested) return;
            resize.Stop();
            resize.Start();
        }
        card.SizeChanged += (_, _) => QueueResize();
        card.ZoomChanged += QueueResize;
        card.IsVisibleChanged += (_, _) => { if (card.IsVisible) QueueResize(); };
        card.PreviewMouseDown+=(_,_)=>card.Focus();
        if(connect)_=ConnectEmbeddedAsync(plan,view);
        if(attachPane&&windowMode==MainWindowMode.Workbench){AttachWorkbenchPane(plan);RelayoutWorkbench();}
    }

    private async Task PasteClipboardAsync(PaneView view)
    {
        if (PaneInputUnavailable(view) is { } reason) { view.Status.Text = reason; return; }
        try { await PasteClipboardDataAsync(view, Clipboard.GetDataObject()); }
        catch (System.Runtime.InteropServices.COMException) { view.Status.Text = "剪贴板正忙，请重试。"; }
        catch (Exception e) when (e is not OutOfMemoryException) { view.Status.Text = "无法粘贴剪贴板内容：" + e.Message; }
    }

    private async Task PasteClipboardDataAsync(PaneView view, IDataObject? data, string? screenshotDirectory = null)
    {
        if (PaneInputUnavailable(view) is { } reason) { view.Status.Text = reason; return; }
        var card = view.Card;
        var text = data?.GetData(DataFormats.UnicodeText) as string;
        if (!string.IsNullOrEmpty(text))
        {
            var bracketed = card.Applied?.BracketedPaste == true;
            var confirmed = false;
            if (TerminalInput.RequiresPasteConfirmation(text, bracketed))
            {
                var preview = System.Text.Encoding.UTF8.GetString(TerminalInput.Paste(text, false, true)!);
                if (preview.Length > 160) preview = preview[..160] + "…";
                confirmed = MessageBox.Show(this, "当前程序未启用括号粘贴。多行内容中的换行可能立即执行命令。确认一次发送这些内容？\n\n" + preview,
                    "确认多行粘贴", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
                if (!confirmed) { view.Status.Text = "已取消多行粘贴，未发送输入。"; return; }
            }
            card.Paste(text, confirmed);
            card.Focus();
            return;
        }
        if (data?.GetData(DataFormats.FileDrop) is string[] files && files.Any(path => !string.IsNullOrWhiteSpace(path)))
        {
            await PastePathsAsync(view, files, "已填入剪贴板中的路径，按回车发送。");
            return;
        }
        if (data?.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
        {
            var directory = screenshotDirectory ?? Path.Combine(Store.Root, "screenshots");
            var frame = BitmapFrame.Create(bitmap);
            frame.Freeze();
            var saved = await Task.Run(() =>
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(frame);
                using var bytes = new MemoryStream();
                encoder.Save(bytes);
                return SaveScreenshot(bytes.GetBuffer().AsSpan(0, (int)bytes.Length), directory);
            });
            await PastePathsAsync(view, [saved], "已保存截图并填入路径：" + saved);
            return;
        }
        view.Status.Text = "剪贴板中没有可粘贴的文本、文件或截图。";
    }

    private static string SaveScreenshot(ReadOnlySpan<byte> png, string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        stream.Write(png);
        return path;
    }

    private static async Task PastePathsAsync(PaneView view, string[] paths, string success)
    {
        if (PaneInputUnavailable(view) is { } reason) { view.Status.Text = reason; return; }
        var formatted = TerminalInput.FormatShellPaths(paths);
        if (formatted.Length == 0) { view.Status.Text = "没有可填入的路径。"; return; }
        var bytes = TerminalInput.Paste(formatted, view.Card.Applied?.BracketedPaste == true)!;
        view.Card.ResumeInput();
        view.Card.Focus();
        if (await WritePaneInputAsync(view, bytes) && PaneInputUnavailable(view) is null) view.Status.Text = success;
    }

    private static string? PaneInputUnavailable(PaneView view)
    {
        if (view.Card.Applied?.ExitCode is { } exitCode) return $"进程已结束（退出码 {exitCode}），可回看输出。";
        if (view.Stop.IsCancellationRequested || view.Finished) return "终端已断开，请重新连接。";
        return view.Client is null ? "终端尚未连接，请等待或重新连接。" : null;
    }

    private static async Task<bool> WritePaneInputAsync(PaneView view, byte[] bytes, TimeSpan? timeout = null)
    {
        if (PaneInputUnavailable(view) is { } reason) { view.Status.Text = reason; return false; }
        var client = view.Client!;
        if (bytes.Length > TerminalPipeClient.MaxInput)
        { view.Status.Text = "输入超过单次 64 KiB 上限，请缩短内容。"; return false; }
        if (bytes.Length > TerminalPipeClient.MaxInput - view.PendingBytes)
        { view.Status.Text = "输入尚在发送，请稍后再试。"; return false; }
        using var deadline = timeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(view.Stop.Token) : null;
        if (timeout is { } limit) deadline!.CancelAfter(limit);
        view.PendingBytes += bytes.Length;
        try { await client.SendInputAsync(bytes, deadline?.Token ?? view.Stop.Token); return true; }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException)
        {
            view.Status.Text = deadline?.IsCancellationRequested == true && !view.Stop.IsCancellationRequested
                ? "发送超时，是否送达未知。请重新连接并核对终端。" : "终端已断开，请重新连接。";
            client.Dispose();
            return false;
        }
        finally { view.PendingBytes -= bytes.Length; }
    }

    private static async Task ResizeEmbeddedAsync(PaneView view)
    {
        if(view.Client is not {} client || !view.Card.IsVisible)return;
        var columns=Math.Clamp((int)(view.Card.ActualWidth/view.Card.CurrentCellWidth),TerminalScreen.MinColumns,TerminalScreen.MaxColumns);
        var rows=Math.Clamp((int)(view.Card.ActualHeight/view.Card.CurrentCellHeight),TerminalScreen.MinRows,TerminalScreen.MaxRows);
        try{await client.SendResizeAsync(columns,rows,view.Stop.Token);}
        catch(Exception e)when(e is IOException or OperationCanceledException or ObjectDisposedException){}
    }

    private async Task ConnectEmbeddedAsync(LaunchItem plan,PaneView view)
    {
        view.ReceivedSnapshot=false;view.Finished=false;view.Reconnect.IsEnabled=false;view.Status.Text="正在连接…";SetConnectingHint(view,true);
        try
        {
            using var client=await TerminalPipeClient.ConnectAsync(plan.Id,TimeSpan.FromSeconds(5),view.Stop.Token);
            view.Client=client;
            view.Status.Text=plan.RemoteExecution is {} remote?$"{remote.Host} · {remote.RemoteWorkingDirectory}":plan.Cwd;
            SetConnectingHint(view,false);
            if(EmbeddedTabs.SelectedItem==view.Tab)view.Card.Focus();
            await ResizeEmbeddedAsync(view);
            view.Card.ReturnToLive();
            await client.PumpAsync(snapshot=>Dispatcher.InvokeAsync(()=>
                {
                    view.Card.Show(snapshot);
                    if (!view.ReceivedSnapshot || snapshot.ExitCode is not null)
                    {
                        view.ReceivedSnapshot = true;
                        UpdateWorkbenchAddButton();
                    }
                    if(snapshot.ExitCode is {} exitCode)view.Status.Text=$"进程已结束（退出码 {exitCode}），可回看和搜索输出；关闭视图将释放输出。";
                }).Task,view.Stop.Token,
                page=>Dispatcher.InvokeAsync(()=>{view.Card.ShowReadback(page);}).Task);
            if (view.Card.Applied?.ExitCode is null) view.Status.Text="终端连接已结束，可尝试重新连接。";
        }
        catch(Exception e)when(e is IOException or TimeoutException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {view.Status.Text="终端连接已结束或无法建立。"+e.Message;}
        finally{view.Client=null;view.ReceivedSnapshot=false;view.Finished=true;SetConnectingHint(view,false);view.Reconnect.IsEnabled=!view.Stop.IsCancellationRequested;UpdateWorkbenchAddButton();}
    }

    private static void SetConnectingHint(PaneView view, bool visible)
    {
        view.ConnectingHint.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        view.RefreshChrome();
    }

#if INTEGRATION_TESTS
    private void ShowConnectingHintForChecks(PaneView view,bool visible) => SetConnectingHint(view,visible);
#endif

    private void ShowEmbeddedClick(object sender,RoutedEventArgs e){EmbeddedPanel.Visibility=Visibility.Visible;if(EmbeddedTabs.SelectedItem is TabItem {Tag:Guid id})embeddedViews[id].Card.Focus();}
    private void HideEmbeddedClick(object sender,RoutedEventArgs e)=>EmbeddedPanel.Visibility=Visibility.Collapsed;
    private void EmbeddedTabChanged(object sender,SelectionChangedEventArgs e)
    {
        if(EmbeddedTabs?.SelectedItem is TabItem {Tag:Guid id}&&embeddedViews.TryGetValue(id,out var view))Dispatcher.BeginInvoke(()=>view.Card.Focus(),DispatcherPriority.Input);
    }
    private async void CloseEmbeddedClick(object sender,RoutedEventArgs e){if(EmbeddedTabs.SelectedItem is TabItem {Tag:Guid id})await GuardAsync(()=>CloseProjectTerminalAsync(id));}
    private void RemoveEmbedded(Guid id,bool detachPane=true)
    {
        if(!embeddedViews.Remove(id,out var view))return;
        view.Stop.Cancel();view.Client?.Dispose();EmbeddedTabs.Items.Remove(view.Tab);
        if(detachPane)DetachWorkbenchPane(id);
        EmbeddedPanel.Visibility=ShowTerminalsButton.Visibility=Visibility.Collapsed;
    }
    protected override void OnClosed(EventArgs e)
    {
        timer.Stop();taskTimer.Stop();
        SessionNotifier.For(this).Reset();
        foreach(var owned in OwnedWindows.Cast<Window>().Where(w=>w.IsVisible).ToArray())try{owned.Close();}catch{}
        foreach(var id in embeddedViews.Keys.ToArray())RemoveEmbedded(id);
        base.OnClosed(e);
    }
}
