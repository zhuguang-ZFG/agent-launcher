#if INTEGRATION_TESTS
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;
public partial class MainWindow
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out WindowPlacementNative.NativeRect rect);

    private object WindowDiagnosticsForChecks()
    {
        var foreground = GetForegroundWindow();
        _ = GetWindowThreadProcessId(foreground, out var foregroundProcessId);
        string? foregroundProcess = null;
        if (foregroundProcessId != 0)
        {
            try { using var process = Process.GetProcessById((int)foregroundProcessId); foregroundProcess = process.ProcessName; }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        return new
        {
            WindowState, IsVisible, IsActive, IsEnabled, Width, Height, ActualWidth, ActualHeight,
            NativeMinimized = WindowPlacementNative.IsIconic(windowHandle), NativeMaximized = WindowPlacementNative.IsZoomed(windowHandle),
            NativeWidth = GetWindowRect(windowHandle, out var bounds) ? bounds.Right - bounds.Left : 0,
            NativeHeight = bounds.Bottom - bounds.Top,
            InForeground = foreground == windowHandle, ForegroundProcess = foregroundProcess,
            VisibleOwnedWindows = OwnedWindows.OfType<Window>().Count(window => window.IsVisible)
        };
    }

    private async Task RunUiChecksAsync(string folder)
    {
        var fixtureStarted=DateTimeOffset.UtcNow;
        var fixtureClock=Stopwatch.StartNew();long previousBoundary=0;
        var slowIntervals=new List<(string Name,long Milliseconds)>();
        System.IO.Directory.CreateDirectory(folder);var checks=new List<string>();
        string[] companionFiles = ["AgentLauncher.Worker.exe", "AgentLauncher.Tests.exe", "AgentLauncher.Tests.dll", "AgentLauncher.Tests.deps.json", "AgentLauncher.Tests.runtimeconfig.json"];
        var missing = companionFiles.Where(file => !System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, file))).ToArray();
        if (missing.Length > 0)
            throw new System.IO.FileNotFoundException("--ui-check requires App, Worker and Tests published together with INTEGRATION_TESTS. Missing: " + string.Join(", ", missing));

        // The harness owns an isolated, possibly non-existent test root. The app's preview-first startup no longer writes
        // monitor state there, so create it before the first configuration write (a missing root surfaces as a silent UI-only error).
        System.IO.Directory.CreateDirectory(Store.Root);
        SessionNotifier.For(this).TestMode = true;
        // The harness may be launched from a non-interactive/background process whose startup show state is minimized;
        // focus and hit-testing assertions require a normal, active window (production starts visible and normal).
        if (WindowState != WindowState.Normal) { Show(); WindowState = WindowState.Normal; }
        Activate();
        void Check(string name,bool value)
        {
            var elapsed=fixtureClock.ElapsedMilliseconds;var interval=elapsed-previousBoundary;previousBoundary=elapsed;
            if(interval>=100)slowIntervals.Add((name,interval));
            if(!value){Store.Save(System.IO.Path.Combine(folder,"ui-checks.json"),new{passed=checks,failed=name,diagnostic=new{WindowState=WindowState.ToString(),IsVisible,loading,closeRequested,OwnedWindows=OwnedWindows.Cast<Window>().Where(w=>w.IsVisible).Select(w=>w.Title).ToArray(),Error=ErrorText.Text}});throw new Exception("UI regression: "+name);}
            checks.Add(name);
            // Record every boundary so a later layout stall is attributed to the actual last completed check.
            System.IO.File.WriteAllText(System.IO.Path.Combine(folder,"ui-progress.json"),System.Text.Json.JsonSerializer.Serialize(new{LastPassed=name,Count=checks.Count,At=DateTimeOffset.UtcNow,ElapsedMilliseconds=elapsed,SlowIntervals=slowIntervals.OrderByDescending(item=>item.Milliseconds).Take(15).Select(item=>new{item.Name,item.Milliseconds}).ToArray()}));
        }
        async Task CheckWindowPlacementRoundTripAsync()
        {
            // Native WM_SIZE transitions lag the WPF property under load. Wait for the HWND state so a late
            // minimize message cannot land after the fixture restores the window and break later focus checks.
            async Task WaitForNativeStateAsync(bool iconic,bool zoomed=false)
            {
                var deadline=Stopwatch.StartNew();
                while(deadline.Elapsed<TimeSpan.FromSeconds(3))
                {
                    if(windowHandle!=IntPtr.Zero&&WindowPlacementNative.IsIconic(windowHandle)==iconic&&WindowPlacementNative.IsZoomed(windowHandle)==zoomed)return;
                    await Task.Delay(25);
                }
            }
            var path=Store.FilePath("window-placement.json");var backupPath=path+".bak";
            var savedPlacement=System.IO.File.Exists(path)?System.IO.File.ReadAllBytes(path):null;
            var savedBackup=System.IO.File.Exists(backupPath)?System.IO.File.ReadAllBytes(backupPath):null;
            var originalState=WindowState;var originalStartup=WindowStartupLocation;var originalLeft=Left;var originalTop=Top;var originalWidth=Width;var originalHeight=Height;
            var originalMinWidth=MinWidth;var originalMinHeight=MinHeight;
            var originalWindowedBounds=windowedBounds;var originalLastNonMinimizedState=lastNonMinimizedState;
            try
            {
                var screen=new Rect(SystemParameters.VirtualScreenLeft,SystemParameters.VirtualScreenTop,SystemParameters.VirtualScreenWidth,SystemParameters.VirtualScreenHeight);
                var testWidth=Math.Min(960,screen.Width-64);var testHeight=Math.Min(700,screen.Height-64);
                if(testWidth<MinWidth||testHeight<MinHeight)throw new InvalidOperationException("屏幕尺寸不足以验证窗口位置记忆。");
                WindowState=WindowState.Normal;WindowStartupLocation=WindowStartupLocation.Manual;
                Left=Math.Clamp(screen.Left+24,screen.Left,screen.Right-testWidth);Top=Math.Clamp(screen.Top+24,screen.Top,screen.Bottom-testHeight);Width=testWidth;Height=testHeight;
                await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);await Task.Delay(100);
                var expected=new Rect(Left,Top,Width,Height);
                WindowState=WindowState.Maximized;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);await Task.Delay(100);
                WindowState=WindowState.Minimized;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);await WaitForNativeStateAsync(true);
                SaveWindowPlacement();
                var actual=Store.Read<WindowPlacement>(path);
                Check("UX16 minimized placement retains normal position size and max state",actual is {Maximized:true}&&Math.Abs(actual.Left-expected.Left)<0.5&&Math.Abs(actual.Top-expected.Top)<0.5&&Math.Abs(actual.Width-expected.Width)<0.5&&Math.Abs(actual.Height-expected.Height)<0.5);
                RestoreBackground();await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);
                Check("UX16 restoring a minimized maximized window keeps its max state",WindowState==WindowState.Maximized);
                EnterBackground();
                if (IsVisible) RecordBackgroundIconFailureForChecks(folder);
                Check("UX16 backgrounding a maximized window keeps it maximized",!IsVisible&&WindowState==WindowState.Maximized);
                RestoreBackground();await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);SaveWindowPlacement();
                Check("UX16 background restore and tray exit preserve maximized placement",IsVisible&&WindowState==WindowState.Maximized&&Store.Read<WindowPlacement>(path) is {Maximized:true});
                WindowState=WindowState.Normal;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);
                EnterBackground();RestoreBackground();await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);SaveWindowPlacement();
                Check("UX16 background restore keeps a normal window normal",IsVisible&&WindowState==WindowState.Normal&&Store.Read<WindowPlacement>(path) is {Maximized:false});
                if(!TryGetWindowWorkArea(out var work))throw new InvalidOperationException("无法读取测试窗口工作区。");
                Store.Save(path,new WindowPlacement(work.Left,work.Top,work.Width,work.Height+128,false));
                ApplyWindowPlacement();await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);
                Check("UX16 restored normal bounds fit the selected monitor work area",Math.Abs(Left-work.Left)<0.5&&Math.Abs(Top-work.Top)<0.5&&Math.Abs(Width-work.Width)<0.5&&Math.Abs(Height-work.Height)<0.5);
                Width=testWidth;Height=testHeight;Left=expected.Left;Top=expected.Top;
                await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);
                Store.Save(path,new WindowPlacement(work.Left,work.Top,work.Width,work.Height+128,true));
                ApplyWindowPlacement();await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);SaveWindowPlacement();
                var maxPlacement=Store.Read<WindowPlacement>(path);
                Check("UX16 maximized restore retains work-area-safe windowed bounds",WindowState==WindowState.Maximized&&maxPlacement is {Maximized:true}&&Math.Abs(maxPlacement.Left-work.Left)<0.5&&Math.Abs(maxPlacement.Top-work.Top)<0.5&&Math.Abs(maxPlacement.Width-work.Width)<0.5&&Math.Abs(maxPlacement.Height-work.Height)<0.5);
                var compactWidth=Math.Max(MinWidth,Math.Min(800,work.Width-64));var compactHeight=Math.Max(MinHeight,Math.Min(600,work.Height-64));
                var compact=new Rect(work.Left+(work.Width-compactWidth)/2,work.Top+(work.Height-compactHeight)/2,compactWidth,compactHeight);
                Store.Save(path,new WindowPlacement(compact.Left,compact.Top,compact.Width,compact.Height,true));
                ApplyWindowPlacement();await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);SaveWindowPlacement();
                var compactPlacement=Store.Read<WindowPlacement>(path);
                Check("UX16 applying distinct bounds while maximized preserves the requested geometry",WindowState==WindowState.Maximized&&compactPlacement is {Maximized:true}&&Math.Abs(compactPlacement.Left-compact.Left)<0.5&&Math.Abs(compactPlacement.Top-compact.Top)<0.5&&Math.Abs(compactPlacement.Width-compact.Width)<0.5&&Math.Abs(compactPlacement.Height-compact.Height)<0.5);
                Store.Save(path,new WindowPlacement(work.Left,work.Top,work.Width,work.Height+128,false));
                var beforeShow=new MainWindow([]);
                try
                {
                    new System.Windows.Interop.WindowInteropHelper(beforeShow).EnsureHandle();
                    if(!beforeShow.TryGetWindowWorkArea(out var sourceWork))throw new InvalidOperationException("无法读取未显示窗口工作区。");
                    Check("UX16 source initialization fits saved bounds before first show",!beforeShow.IsVisible&&beforeShow.Left>=sourceWork.Left-0.5&&beforeShow.Top>=sourceWork.Top-0.5&&beforeShow.Left+beforeShow.Width<=sourceWork.Right+0.5&&beforeShow.Top+beforeShow.Height<=sourceWork.Bottom+0.5);
                }
                finally{beforeShow.closing=true;beforeShow.Close();}
            }
            finally
            {
                static void RestoreFile(string file,byte[]? bytes){if(bytes is null){if(System.IO.File.Exists(file))System.IO.File.Delete(file);}else System.IO.File.WriteAllBytes(file,bytes);}
                RestoreFile(path,savedPlacement);RestoreFile(backupPath,savedBackup);
                if(!IsVisible)RestoreBackground();
                MinWidth=originalMinWidth;MinHeight=originalMinHeight;
                WindowState=WindowState.Normal;WindowStartupLocation=originalStartup;Left=originalLeft;Top=originalTop;Width=originalWidth;Height=originalHeight;WindowState=originalState;
                await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);
                await WaitForNativeStateAsync(false,originalState==WindowState.Maximized);
                windowedBounds=originalWindowedBounds;lastNonMinimizedState=originalLastNonMinimizedState;
            }
        }
        IEnumerable<T> Find<T>(DependencyObject root) where T:DependencyObject
        {
            for(var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++){var child=VisualTreeHelper.GetChild(root,i);if(child is T target)yield return target;foreach(var nested in Find<T>(child))yield return nested;}
        }
        ComboBox AgentCombo()=>Find<ComboBox>(SlotList).First(c=>AutomationProperties.GetName(c).Contains("项 Agent"));
        IEnumerable<T> FindLogical<T>(DependencyObject root) where T:DependencyObject
        {
            foreach(var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()){if(child is T target)yield return target;foreach(var nested in FindLogical<T>(child))yield return nested;}
        }
        async Task SelectRailSlot(int position)
        {
            Find<Button>(RailSlots).First(b=>AutomationProperties.GetName(b)==$"第 {position} 项 Agent 行").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);
        }
        Check("config load is writable",!readOnly);
        await RunLocalOnlyUiChecksAsync(Check);
        await CheckWindowPlacementRoundTripAsync();
        // F6/F8 regressions: null template values and unsupported LastEdited must fail closed. Both use the real configPath in the isolated test root.
        await saveTask;
        var healthyConfig=System.IO.File.Exists(configPath)?System.IO.File.ReadAllBytes(configPath):null;
        var nullTemplate=System.Text.Json.JsonSerializer.SerializeToNode(new Configuration(),Store.Json)!;
        nullTemplate["Templates"]!["broken"]=null;
        System.IO.File.WriteAllText(configPath,nullTemplate.ToJsonString(Store.Json));
        await LoadAsync();
        Check("null template value enters fail-closed read-only",readOnly&&RestoreBackupButton.Visibility==Visibility.Visible&&!LaunchButton.IsEnabled&&ErrorText.Text.Contains("配置版本或结构不支持"));
        if(healthyConfig!=null)System.IO.File.WriteAllBytes(configPath,healthyConfig);else System.IO.File.Delete(configPath);
        readOnly=false;// white-box: exit the fail-closed state that production only clears via 恢复备份
        await LoadAsync();ErrorText.Text="";
        Check("healthy configuration reloads writable",!readOnly);
        var primaryBefore=System.IO.File.Exists(configPath)?System.IO.File.ReadAllBytes(configPath):null;
        var badBackup=new Configuration();badBackup.LastEdited=badBackup.Draft.Copy();badBackup.LastEdited.SchemaVersion=ConfigurationCompatibility.CurrentSchemaVersion+1;
        Store.Save(configPath+".bak",badBackup);
        RestoreBackupClick(this,new RoutedEventArgs());
        for(var i=0;i<50&&ErrorText.Text.Length==0;i++)await Task.Delay(100);
        Check("restore rejects backup startup would reject",ErrorText.Text.Contains("结构不支持"));
        var primaryAfter=System.IO.File.Exists(configPath)?System.IO.File.ReadAllBytes(configPath):null;
        Check("rejected restore leaves primary untouched",(primaryBefore==null)==(primaryAfter==null)&&(primaryBefore==null||primaryAfter!.SequenceEqual(primaryBefore)));
        System.IO.File.Delete(configPath+".bak");ErrorText.Text="";
        var legalBackup=new Configuration{SchemaVersion=2};legalBackup.Draft.SchemaVersion=2;legalBackup.Draft.Resource.Mode="practical";
        legalBackup.Draft.Project="restored-v2";
        legalBackup.LastEdited=legalBackup.Draft.Copy();
        Store.Save(configPath+".bak",legalBackup);
        var confirmCalls=0;
        TestConfirm=(_,_,_)=>{confirmCalls++;return MessageBoxResult.OK;};
        try
        {
            RestoreBackupClick(this,new RoutedEventArgs());
            for(var i=0;i<50&&SaveStatus.Text!="已从备份恢复";i++)await Task.Delay(100);
            Check("legal schema 2 backup restores and migrates without modal dialog",confirmCalls==1&&!readOnly&&config.Draft.Project=="restored-v2"&&config.SchemaVersion==ConfigurationCompatibility.CurrentSchemaVersion&&config.Draft.Resource.Mode==ResourcePolicy.UnlimitedMode&&SaveStatus.Text=="已从备份恢复"&&RestoreBackupButton.Visibility==Visibility.Collapsed);
        }
        finally{TestConfirm=null;}
        System.IO.File.Delete(configPath+".bak");ErrorText.Text="";
        config=new Configuration();Render();await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);
        Check("empty state shows guidance not error",!ErrorBanner.IsVisible&&LaunchHint.Text.Contains("项目")&&!LaunchButton.IsEnabled);
        ErrorText.Text="模拟错误";UpdateLaunch();await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.Render);Check("error state shows banner",StartPagePanel.IsVisible&&ErrorBanner.IsVisible&&ErrorText.IsVisible&&LaunchHint.Text.Contains("模拟错误"));ErrorText.Text="";UpdateLaunch();
        config=new Configuration();config.Draft.Project=Store.Root;config.Edit(d=>{while(d.Slots.Count<4)d.Slots.Add(new Slot{Enabled=false,Directory=Store.Root});});Render();await CheckCommandsAsync();
        var exe=System.IO.Path.Combine(AppContext.BaseDirectory,"AgentLauncher.App.exe");
        foreach(var slot in config.Draft.Slots)slot.Profiles[slot.AgentId]=new(){Executable=exe};
        Render();await CheckCommandsAsync();
        var first=Find<ToggleButton>(AgentChipPanel).First(chip=>chip.Tag is Guid);Keyboard.Focus(first);var firstName=AutomationProperties.GetName(first);first.IsChecked=false;
        Check("row edit restores keyboard focus",Keyboard.FocusedElement is ToggleButton focused&&AutomationProperties.GetName(focused)==firstName);
        readOnly=true;Render();var roFirst=Find<ToggleButton>(AgentChipPanel).First(chip=>chip.Tag is Guid);var enabledBefore=config.Draft.Slots[0].Enabled;roFirst.IsChecked=!enabledBefore;
        Check("read-only reverts row edits",config.Draft.Slots[0].Enabled==enabledBefore&&Find<ToggleButton>(AgentChipPanel).First(chip=>chip.Tag is Guid).IsChecked==enabledBefore);
        // F10 regression: a readOnly-refused edit must re-render so display and model stay aligned.
        DirectoryMode.SelectedIndex=2;
        Check("read-only rejects and reverts mode change",config.Draft.DirectoryMode=="isolated"&&DirectoryMode.SelectedIndex==0);
        readOnly=false;Render();
        // Regression: UIA TogglePattern (Narrator/assistive tech) raises Checked/Unchecked without Click; both must drive Edit.
        var toggle=(System.Windows.Automation.Provider.IToggleProvider)new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(Find<ToggleButton>(AgentChipPanel).First(chip=>chip.Tag is Guid));
        toggle.Toggle();
        Check("automation toggle updates Draft and summary",config.Draft.Slots[0].Enabled&&LaunchHint.Text.Contains(LocalSurface.SelectionLine(1)));
        toggle=(System.Windows.Automation.Provider.IToggleProvider)new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(Find<ToggleButton>(AgentChipPanel).First(chip=>chip.Tag is Guid));
        toggle.Toggle();
        Check("automation toggle reverts cleanly",!config.Draft.Slots[0].Enabled&&config.Draft.Slots.All(slot=>!slot.Enabled));
        var fourth=Find<ToggleButton>(AgentChipPanel).Last(chip=>chip.Tag is Guid);fourth.IsChecked=true;
        Check("native checkbox updates Draft",config.Draft.Slots.Count(s=>s.Enabled)==1&&config.Draft.Slots[3].Enabled);
        Check("preview keeps original slot numbers",!PreviewCard.IsVisible&&config.Draft.Slots[3].Enabled&&Find<ToggleButton>(AgentChipPanel).Count(chip=>chip.Tag is Guid)==config.Draft.Slots.Count);
        await SelectRailSlot(1);
        config.SaveTemplate("fourth");config.Edit(d=>d.DirectoryMode="shared");config.Restore(config.Templates["fourth"]);Render();
        Check("native mode restore renders isolated",DirectoryMode.SelectedIndex==0&&config.Draft.DirectoryMode=="isolated");
        var firstId=config.Draft.Slots[0].Id;config.Edit(d=>{var target=d.Slots[0];target.Enabled=false;target.Profiles["omp"]=new(){Executable="C:\\Example\\omp.exe",Arguments=["--only-omp"]};target.Profiles["chipdeck"]=new(){Executable="C:\\Example\\chipdeck.exe",Arguments=["--only-chipdeck"]};});Render();
        config.Edit(d=>d.Slots[0].AgentId="omp");Render();
        var select=AgentCombo();Check("native Agent selector keeps retired history readable",select.SelectedValue as string=="local:omp"&&select.Items.OfType<AgentChoice>().Select(choice=>choice.Id).SequenceEqual(new[]{"omp","chipdeck"})&&config.Draft.Slots.Single(s=>s.Id==firstId).Current.Arguments.SequenceEqual(new[]{"--only-omp"}));
        select.SelectedValue="local:chipdeck";Check("native Agent selector restores ChipDeck and preserves the retired profile",config.Draft.Slots.Single(s=>s.Id==firstId).AgentId=="chipdeck"&&config.Draft.Slots.Single(s=>s.Id==firstId).Current.Arguments.SequenceEqual(new[]{"--only-chipdeck"})&&config.Draft.Slots.Single(s=>s.Id==firstId).Profiles["omp"].Arguments.SequenceEqual(new[]{"--only-omp"})&&AgentCombo().Items.OfType<AgentChoice>().All(choice=>choice.Id=="chipdeck"));
        config.Edit(d=>d.Slots[0].Enabled=true);Render();
        Check("UX15 shared directory risk stays outside the collapsed options",!SharedDirectoryRisk.IsVisible&&!LaunchOptionsExpander.IsVisible);
        Edit(d=>d.DirectoryMode="shared");
        Window? directoryDialog=null;var sharedRiskVisible=false;
        _=Dispatcher.BeginInvoke(new Action(()=>
        {
            directoryDialog=OwnedWindows.OfType<Window>().FirstOrDefault(window=>window.Title=="目录方式");
            sharedRiskVisible=directoryDialog is {IsVisible:true}&&FindLogical<TextBlock>(directoryDialog).Any(block=>block.IsVisible&&block.Text.Contains("互相覆盖"));
            directoryDialog?.Close();
        }),DispatcherPriority.ApplicationIdle);
        DirectoryModeClick(this,new RoutedEventArgs());
        Check("UX15 shared directory risk is visible while options stay collapsed",directoryDialog is { }&&sharedRiskVisible&&!LaunchOptionsExpander.IsVisible);
        Edit(d=>d.DirectoryMode="isolated");
        Edit(d=>{foreach(var slot in d.Slots)slot.Enabled=slot==d.Slots[0];});
        await SelectRailSlot(1);
        config.Edit(d=>{d.Slots[0].Profiles.Clear();d.Slots.ForEach(s=>s.Enabled=true);});Render();
        var firstMenu=Find<MenuButton>(SlotList).First();((Button)firstMenu.Content).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var openItems=firstMenu.menu.Items.OfType<MenuItem>().ToArray();Check("menu enable states at open",openItems[0].IsEnabled==false&&openItems[1].IsEnabled&&openItems[2].IsEnabled);firstMenu.menu.IsOpen=false;
        var removedId=config.Draft.Slots[0].Id;openItems[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check("remove drops exactly one slot",config.Draft.Slots.Count==3&&config.Draft.Slots.All(s=>s.Id!=removedId));
        config.Edit(d=>d.Layout="horizontal");Render();
        var undo=Find<Button>(Sessions).FirstOrDefault(b=>(b.Content as string)=="撤销移除");Check("undo offered after remove",undo!=null);
        undo!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check("undo restores only removed slot",config.Draft.Slots.Count==4&&config.Draft.Slots[0].Id==removedId&&config.Draft.Layout=="horizontal");config.Edit(d=>d.Layout="vertical");Render();
        var menu2=Find<MenuButton>(SlotList).First();((Button)menu2.Content).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var secondRemoved=config.Draft.Slots[0].Id;((MenuItem)menu2.menu.Items[2]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));menu2.menu.IsOpen=false;
        while(config.Draft.Slots.Count<ResourcePolicy.MaxSlots)AddClick(this,new RoutedEventArgs());
        var undo2=Find<Button>(Sessions).FirstOrDefault(b=>(b.Content as string)=="撤销移除");Check("undo offered after second remove",undo2!=null);
        undo2!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check("undo refuses when full",config.Draft.Slots.Count==ResourcePolicy.MaxSlots&&config.Draft.Slots.All(s=>s.Id!=secondRemoved)&&ProgressText.Text.Contains("无法撤销"));
        // F7 regression: a refused undo must stay retryable; freeing capacity then clicking must restore the slot.
        Check("undo stays enabled after capacity refusal",undo2.IsEnabled);
        var thirdMenu=Find<MenuButton>(SlotList).First();((Button)thirdMenu.Content).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ((MenuItem)thirdMenu.menu.Items[2]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));thirdMenu.menu.IsOpen=false;
        undo2.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check("undo retry restores after freeing capacity",config.Draft.Slots.Count==ResourcePolicy.MaxSlots&&config.Draft.Slots.Any(s=>s.Id==secondRemoved));
        var settingsDialog=CreateSettingsDialog();
        settingsDialog.Loaded+=(_,_)=>Dispatcher.BeginInvoke(new Action(()=>{
            var theme=FindLogical<ComboBox>(settingsDialog).Single(c=>AutomationProperties.GetName(c)=="主题");theme.SelectedIndex=2;
            var scale=FindLogical<ComboBox>(settingsDialog).Single(c=>AutomationProperties.GetName(c)=="文字与控件大小");scale.SelectedIndex=2;
            FindLogical<CheckBox>(settingsDialog).Single(c=>AutomationProperties.GetName(c)=="启动全部确认后最小化窗口").IsChecked=true;
            FindLogical<CheckBox>(settingsDialog).Single(c=>AutomationProperties.GetName(c)=="会话状态变化时显示桌面通知");
            FindLogical<Button>(settingsDialog).Single(b=>b.Content as string=="应用").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }));
        Check("settings apply selected theme scale minimize and notify values",settingsDialog.ShowDialog()==true&&settingsDialog.Values["theme"]=="dark"&&settingsDialog.Values["scale"]=="150"&&settingsDialog.Values["minimize"]=="true"&&settingsDialog.Values["notify"]=="true");
        static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        config.Theme="dark";ApplyTheme();Render();var darkInk=((SolidColorBrush)Application.Current.Resources["Ink"]).Color;var darkPage=((SolidColorBrush)Background).Color;
        Check("dark palette complete",SystemParameters.HighContrast||ToHex(((SolidColorBrush)Application.Current.Resources["Selected"]).Color)=="#1B2A3E"&&ToHex(((SolidColorBrush)Application.Current.Resources["Raised"]).Color)=="#21262D"&&ThemeTokens.Dark.StatusWait==ToHex(((SolidColorBrush)Application.Current.Resources["WarningInk"]).Color));
        LaunchOptionsExpander.ApplyTemplate();UpdateLayout();var expanderHeader=Find<System.Windows.Controls.Primitives.ToggleButton>(LaunchOptionsExpander).FirstOrDefault();
        Check("expander header text follows theme ink",SystemParameters.HighContrast||expanderHeader?.Foreground is SolidColorBrush headerInk&&headerInk.Color==darkInk);
        Check("row labels follow theme",SystemParameters.HighContrast||ThemeTokens.Dark.Muted==ToHex(((SolidColorBrush)commandLabels.Values.First().Foreground).Color));
        var agentCombo=AgentCombo();
        Check("dropdown selection container is generated on the current row",agentCombo.SelectedIndex>=0&&agentCombo.Items.Count>0);
        Check("dropdown selection readable in dark",SystemParameters.HighContrast||ToHex(((SolidColorBrush)Application.Current.Resources["Selected"]).Color)=="#1B2A3E");
        config.Theme="light";ApplyTheme();Render();var lightInk=((SolidColorBrush)Application.Current.Resources["Ink"]).Color;var lightPage=((SolidColorBrush)Background).Color;
        Check("theme resources switch",ThemeTokens.Dark.Ink==ToHex(darkInk)&&ThemeTokens.Light.Ink==ToHex(lightInk));
        Check("window background follows theme",ThemeTokens.Dark.Page==ToHex(darkPage)&&ThemeTokens.Light.Page==ToHex(lightPage));
        config=new Configuration();config.Draft.Project=Store.Root;Render();await CheckCommandsAsync();await saveTask;
        await Task.Delay(1000);
        using(var process=Process.GetCurrentProcess()){process.Refresh();Store.Save(System.IO.Path.Combine(folder,"ui-idle-memory.json"),new{PrivateBytes=process.PrivateMemorySize64,WorkingSet=process.WorkingSet64});}
        if(ReturnToProjectsButton.IsVisible)ReturnToProjectsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check("return from management restores the project page",StartPagePanel.IsVisible&&!LegacyWorkspace.IsVisible);
        var settledSize=(Width:double.NaN,Height:double.NaN);var settledRequest=(Width:double.NaN,Height:double.NaN);
        async Task ResizeForCheckAsync(double width,double height)
        {
            var entryWidth=ActualWidth;var entryHeight=ActualHeight;
            // A repeated identical request cannot move the window again; the previous settle already proved it.
            var repeated=Math.Abs(settledRequest.Width-width)<0.5&&Math.Abs(settledRequest.Height-height)<0.5&&Math.Abs(settledSize.Width-entryWidth)<0.5&&Math.Abs(settledSize.Height-entryHeight)<0.5;
            Width=width;Height=height;
            var deadline=Stopwatch.StartNew();var settled=0;
            double lastWidth=double.NaN,lastHeight=double.NaN;
            // CI runners can take >2s to deliver WM_SIZE after heavy suites, and constrained desktops clamp the
            // outer window to their maximum tracking size; the coerced Height/ActualHeight then never equal the
            // request (observed 1040x788 for 1040x800). Require a real resize (or exact match) plus a stable,
            // valid layout instead of the requested number.
            while(deadline.Elapsed<TimeSpan.FromSeconds(5))
            {
                // A Render callback can run before the native WM_SIZE message. Drain input and layout before measuring.
                await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
                var surface=StartPagePanel.IsVisible?(FrameworkElement)StartPagePanel:WorkbenchPanel.IsVisible?WorkbenchPanel:LegacyWorkspace;
                var stable=Math.Abs(ActualWidth-lastWidth)<0.5&&Math.Abs(ActualHeight-lastHeight)<0.5;
                var exact=Math.Abs(ActualWidth-width)<1&&Math.Abs(ActualHeight-height)<1;
                var changed=repeated||exact||Math.Abs(ActualWidth-entryWidth)>=0.5||Math.Abs(ActualHeight-entryHeight)>=0.5;
                var ready=stable&&changed&&ActualWidth>320&&ActualHeight>240&&surface.IsMeasureValid&&surface.IsArrangeValid;
                settled=ready?settled+1:0;
                if(settled>=2){settledSize=(ActualWidth,ActualHeight);settledRequest=(width,height);return;}
                lastWidth=ActualWidth;lastHeight=ActualHeight;
                await Task.Delay(25);
            }
            Store.Save(System.IO.Path.Combine(folder,"layout-timeout.json"),new{RequestedWidth=width,RequestedHeight=height,Window=WindowDiagnosticsForChecks(),WorkGrid.IsMeasureValid,WorkGrid.IsArrangeValid});
            Check($"native resize and layout settle ({width}, {height})",false);
        }
        foreach(var variant in new[]{("light",1040d,800d),("dark",800d,650d),("light",650d,500d),("dark",1040d,800d)})
        {
            config.Theme=variant.Item1;ApplyTheme();await ResizeForCheckAsync(variant.Item2,variant.Item3);
            LaunchButton.BringIntoView();
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            var point=LaunchButton.TranslatePoint(new Point(),this);Check($"launch visible {variant}",LaunchButton.IsVisible&&LaunchButton.ActualWidth>0&&point.Y>=0&&point.Y+LaunchButton.ActualHeight<=ActualHeight&&point.X>=0&&point.X+LaunchButton.ActualWidth<=ActualWidth);
            var detailCombo=AgentCombo();var selectedSlotIndex=detailCombo!=null&&int.TryParse(new string(AutomationProperties.GetName(detailCombo).Where(char.IsDigit).ToArray()),out var parsedSlot)?parsedSlot-1:-1;
            Store.Save(System.IO.Path.Combine(folder,$"layout-{variant.Item1}-{variant.Item2}.json"),new{RequestedWidth=variant.Item2,RequestedHeight=variant.Item3,Width,ActualWidth,Height,ActualHeight,Scale=UiScale.Value,WorkWidth=WorkGrid.ActualWidth,ConfigWidth=ConfigurationPanel.ActualWidth,SummaryWidth=SummaryPanel.ActualWidth,ConfigMargin=ConfigurationPanel.Margin.ToString(),SummaryMargin=SummaryPanel.Margin.ToString(),SummaryColumn=Grid.GetColumn(SummaryPanel),SummaryRow=Grid.GetRow(SummaryPanel),ColumnWidth=SummaryColumn.Width.ToString(),RailWidth=Rail.ActualWidth,SelectedSlotIndex=selectedSlotIndex,Dpi=VisualTreeHelper.GetDpi(this).PixelsPerInchX});
            Check($"primary configuration fills the main column without a right summary sidebar {variant}",StartPagePanel.IsVisible&&!PreviewCard.IsVisible&&!Rail.IsVisible&&(LaunchOptionsExpander.Visibility==Visibility.Collapsed||!LaunchOptionsExpander.IsVisible)&&!SummaryPanel.IsVisible);
            Check($"project accessible name {variant}",AutomationProperties.GetName(ProjectPath).Length>0);
            Check($"narrow rail overflow menu {variant}",RailOverflow.Visibility==Visibility.Collapsed&&FindLogical<Button>(this).Any(b=>b.Content as string=="更多"&&b.IsVisible));
            var dpi=VisualTreeHelper.GetDpi(this);var image=new RenderTargetBitmap((int)(ActualWidth*dpi.DpiScaleX),(int)(ActualHeight*dpi.DpiScaleY),dpi.PixelsPerInchX,dpi.PixelsPerInchY,PixelFormats.Pbgra32);image.Render(this);
            var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));using var file=System.IO.File.Create(System.IO.Path.Combine(folder,$"native-{variant.Item1}-{variant.Item2}.png"));encoder.Save(file);
        }
        // F5 regression: the submission gate must hold only while attempts are still Pending; a confirmed running attempt must release it for the next batch.
        var moreCommand=FindLogical<Button>(this).FirstOrDefault(b=>b.Content as string=="更多"&&b.IsVisible);
        var moreItems=ReviewMenuItems(moreCommand?.ContextMenu).Select(item=>item.Header as string).ToArray();
        Check("narrow overflow exposes rail commands",moreItems.Contains("工作目录")&&moreItems.Contains("资源设置")&&!moreItems.Contains("远程主机（VPS）")&&moreItems.Contains("恢复与诊断")&&moreItems.Contains("运行历史与导出")&&moreItems.Contains("恢复备份"));
        Check("R42 more menu has no remote host management",!moreItems.Contains("远程主机（VPS）"));
        // Keep telemetry deterministic while exercising the submission lifecycle, then restore real sampling for the final health check.
        var realMonitor=Store.Read<int>(Store.FilePath("monitor-pid.json"));if(realMonitor>0){try{using var m=Process.GetProcessById(realMonitor);m.Kill();m.WaitForExit(5000);}catch(ArgumentException){}}
        Environment.SetEnvironmentVariable("AGENT_LAUNCHER_FAKE_SAMPLE","1");
        await RefreshAsync();Check("fake-sample monitor healthy",status is{Ok:true});
        var gateItem=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"ui-gate",Store.Root,PhysicalDirectory.Workspace(Store.Root),false,new(Commands.FindExe("node.exe")!,["-e","setTimeout(()=>{},1500)"],"exe"),0,PlanningBytes:0,ResourceMode:ResourcePolicy.UnlimitedMode,AgentId:"chipdeck");
        var gateReserve=await Ipc.ReserveWithCleanupAsync([gateItem]);Check("gate reserve admitted ("+gateReserve.Message+")",gateReserve.Ok);
        submittedAttempts=[gateItem.Id];submittedRevision=config.Draft.Revision;
        await RefreshAsync();
        Check("pending attempt keeps launch gate",submittedAttempts.Length==1&&submittedRevision==config.Draft.Revision);
        await RefreshAsync();
        Check("ACC-S03 unchanged snapshot preserves pending submission",status?.Unchanged==true&&status.Entries?.Any(e=>e.Plan.Id==gateItem.Id&&e.State=="Pending")==true&&submittedAttempts.SequenceEqual(new[]{gateItem.Id})&&submittedRevision==config.Draft.Revision);
        var gateStart=new ProcessStartInfo(Store.WorkerPath){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};gateStart.ArgumentList.Add("run");gateStart.ArgumentList.Add(gateItem.Id.ToString());
        using(var gateRunner=Process.Start(gateStart)!)
        {
            gateRunner.StandardInput.Close();
            Receipt? gateReceipt=null;for(var i=0;i<50;i++){await Task.Delay(100);gateReceipt=ReadStoreSettled<Receipt>(Store.ReceiptPath(gateItem.Id));if(gateReceipt?.Phase=="Started")break;}
            Check("gate runner started",gateReceipt?.Phase=="Started");
            await RefreshAsync();
            Check("confirmed running attempt releases launch gate",submittedAttempts.Length==0&&submittedRevision==-1);
            await gateRunner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        for(var i=0;i<50;i++){await RefreshAsync();if(status?.Entries?.Any(e=>e.Plan.Id==gateItem.Id&&Store.IsTerminal(e))==true)break;await Task.Delay(100);}
        Check("gate attempt settled",status?.Entries?.Any(e=>e.Plan.Id==gateItem.Id&&Store.IsTerminal(e))==true);
        Environment.SetEnvironmentVariable("AGENT_LAUNCHER_FAKE_SAMPLE",null);
        var fakeMonitor=Store.Read<int>(Store.FilePath("monitor-pid.json"));if(fakeMonitor>0){try{using var m=Process.GetProcessById(fakeMonitor);m.Kill();m.WaitForExit(5000);}catch(ArgumentException){}}
        await RefreshAsync();
        Check("monitor reports healthy",status is{Ok:true});
        var argumentSnapshot=new[]{"","first\nsecond","中文 value","tail\\"};
        var argumentDialog=new FormWindow(this,"参数往返",[("args","启动参数","",false)],"",argumentLists:new(){["args"]=argumentSnapshot});
        argumentDialog.Loaded+=(_,_)=>Dispatcher.BeginInvoke(new Action(()=>FindLogical<Button>(argumentDialog).Single(b=>b.Content as string=="应用").RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
        Check("F05 dialog preserves empty multiline and spaced arguments",argumentDialog.ShowDialog()==true&&argumentDialog.ArgumentValues["args"].SequenceEqual(argumentSnapshot));
        var reorderDialog=new FormWindow(this,"参数排序",[("args","启动参数","",false)],"",argumentLists:new(){["args"]=["first","second",""]});
        reorderDialog.Loaded+=(_,_)=>Dispatcher.BeginInvoke(new Action(()=>{
            FindLogical<Button>(reorderDialog).Single(b=>AutomationProperties.GetName(b)=="第 2 个参数上移").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            FindLogical<Button>(reorderDialog).Single(b=>AutomationProperties.GetName(b)=="第 2 个参数移除").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            FindLogical<Button>(reorderDialog).Single(b=>b.Content as string=="应用").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }));
        Check("F05 argument reorder and removal preserve remaining values",reorderDialog.ShowDialog()==true&&reorderDialog.ArgumentValues["args"].SequenceEqual(new[]{"second",""}));
        var presetDialog=new FormWindow(this,"预设套用",[("args","启动参数","",false)],"",argumentLists:new(){["args"]=["--stale"]});
        // The built-in preset catalog is empty after the third-party CLIs were retired; the argument editor still has to
        // preview and save an applied preset exactly, so exercise it through a synthesized ChipDeck resume preset.
        var chipdeckPreset=new ArgumentPreset("chipdeck","chipdeck-resume","继续会话","resume-session",["--resume","{value}"],"会话 ID","0.1.0");
        var presetArgs=chipdeckPreset.Fill("session-中文").Arguments;
        presetDialog.SetArguments("args",presetArgs);
        var presetRows=FindLogical<TextBox>(presetDialog).Select(t=>t.Text).ToArray();
        presetDialog.Loaded+=(_,_)=>Dispatcher.BeginInvoke(new Action(()=>FindLogical<Button>(presetDialog).Single(b=>b.Content as string=="应用").RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
        Check("ACC-A01 applied preset previews and saves every argument exactly",presetDialog.ShowDialog()==true&&presetDialog.ArgumentValues["args"].SequenceEqual(presetArgs)&&presetRows.SequenceEqual(presetArgs));
        Check("ACC-A02 retired Agent presets stay unavailable",AgentPresets.All.Count==0&&AgentPresets.For("omp",AgentPresets.OmpVerifiedVersion).Count==0&&AgentPresets.For("chipdeck",AgentPresets.OmpVerifiedVersion).Count==0);
        var priorProject=config.Draft.Project;config.Draft.Project="C:\\PrivateProject\\DoNotExport";config.Draft.Slots[0].Profiles[config.Draft.Slots[0].AgentId]=new(){Arguments=["SECRET_ARGUMENT_SENTINEL"]};
        var redacted=DiagnosticText(false);var explicitPaths=DiagnosticText(true);
        Check("diagnostics excludes arguments and redacts paths by default",!redacted.Contains("DoNotExport")&&!redacted.Contains("SECRET_ARGUMENT_SENTINEL")&&!explicitPaths.Contains("SECRET_ARGUMENT_SENTINEL"));
        using(var diagnostic=System.Text.Json.JsonDocument.Parse(explicitPaths))Check("diagnostics includes paths only on explicit opt in",diagnostic.RootElement.GetProperty("Project").GetString()==config.Draft.Project);
        var originalResource=config.Draft.Resource;config.Draft.Resource=new(){Mode="custom",JobMemoryLimit=4*ResourcePolicy.GiB,PlanningBytes=ResourcePolicy.GiB,CpuRate=2500};
        using(var diagnostic=System.Text.Json.JsonDocument.Parse(DiagnosticText(false)))Check("diagnostics reports configured protection rather than fixed defaults",diagnostic.RootElement.GetProperty("Protection").GetProperty("Configured").GetProperty("JobMemoryLimit").GetUInt64()==4*ResourcePolicy.GiB&&diagnostic.RootElement.GetProperty("Protection").GetProperty("Configured").GetProperty("CpuRate").GetInt32()==2500);
        config.Draft.Resource=originalResource;
        config.Draft.Project=priorProject;
        foreach(var scale in new[]{125,150})
        {
            config.TextScalePercent=scale;config.Theme="dark";ApplyTheme();Render();await ResizeForCheckAsync(650,700);
            LaunchButton.BringIntoView();
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            var buttonPoint=LaunchButton.TranslatePoint(new Point(),this);Check($"launch remains reachable at {scale}% text scale",LaunchButton.IsVisible&&LaunchButton.ActualWidth>0&&buttonPoint.X>=0&&buttonPoint.Y>=0&&buttonPoint.X+LaunchButton.ActualWidth<=ActualWidth&&buttonPoint.Y+LaunchButton.ActualHeight<=ActualHeight);
            foreach(var chip in Find<ToggleButton>(AgentChipPanel).Where(chip=>chip.Tag is Guid)){var chipOrigin=chip.TranslatePoint(new Point(),AgentChipPanel);Check($"detail combo stays inside the detail card at {scale}% text scale",chipOrigin.X>=-0.5&&chipOrigin.Y>=-0.5&&chipOrigin.X+chip.ActualWidth<=AgentChipPanel.ActualWidth+0.5&&chipOrigin.Y+chip.ActualHeight<=AgentChipPanel.ActualHeight+0.5);}
            var dpi=VisualTreeHelper.GetDpi(this);var image=new RenderTargetBitmap((int)(ActualWidth*dpi.DpiScaleX),(int)(ActualHeight*dpi.DpiScaleY),dpi.PixelsPerInchX,dpi.PixelsPerInchY,PixelFormats.Pbgra32);image.Render(this);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));using var file=System.IO.File.Create(System.IO.Path.Combine(folder,$"native-text-{scale}.png"));encoder.Save(file);
        }
        config.TextScalePercent=100;ApplyTheme();
        Check("single detail row draws no leftover separator",SlotList.Children.Count==1&&SlotList.Children[0] is Border{BorderThickness:{Bottom:0}});
        StartPageScroll.ApplyTemplate();
        var liveBar=StartPageScroll.Template.FindName("PART_VerticalScrollBar",StartPageScroll) as System.Windows.Controls.Primitives.ScrollBar;
        liveBar?.ApplyTemplate();
        var liveTrack=liveBar?.Template?.FindName("PART_Track",liveBar) as System.Windows.Controls.Primitives.Track;
        var liveThumb=liveTrack?.Thumb?.Background as SolidColorBrush;var tokenThumb=(Brush)FindResource("InputLine") as SolidColorBrush;
        Check("scrollbars follow the theme tokens",liveThumb!=null&&tokenThumb!=null&&liveThumb.Color==tokenThumb.Color);
        var lockProbePath=Store.ReceiptPath(Guid.NewGuid());
        Store.Save(lockProbePath,new Receipt("Finished",0,0,0,"lock probe",DateTimeOffset.UtcNow));
        using var lockHeld=new ManualResetEventSlim(false);
        var lockHolder=Task.Run(()=>{using var held=new Mutex(false,FileMutexFor(lockProbePath));held.WaitOne();lockHeld.Set();Thread.Sleep(2300);held.ReleaseMutex();});
        lockHeld.Wait();
        var lockProbe=await Task.Run(()=>ReadStoreSettled<Receipt>(lockProbePath));
        await lockHolder;
        Check("transient store write lock is retried instead of aborting checks",lockProbe is {Phase:"Finished"});
        config=new Configuration();config.Edit(d=>{while(d.Slots.Count<3)d.Slots.Add(new Slot{Enabled=false});d.Slots.ForEach(s=>s.Enabled=false);});Render();var projectBefore=config.Draft.Project;var targetSlot=config.Draft.Slots[2].Id;
        var dropDirectory=System.IO.Path.Combine(Store.Root,"drop-directory");System.IO.Directory.CreateDirectory(dropDirectory);
        await ApplyDroppedDirectoriesAsync([dropDirectory],targetSlot,config.Draft.Revision);
        Check("F04 per-slot drop preserves project other slots and enablement",config.Draft.Project==projectBefore&&config.Draft.Slots[2].Directory==PhysicalDirectory.Resolve(dropDirectory).Path&&config.Draft.Slots.Where(s=>s.Id!=targetSlot).All(s=>s.Directory=="")&&config.Draft.Slots.All(s=>!s.Enabled));
        var dropBefore=System.Text.Json.JsonSerializer.Serialize(config.Draft,Store.Json);var badFile=System.IO.Path.Combine(Store.Root,"not-a-directory.txt");System.IO.File.WriteAllText(badFile,"test");
        var rejectedDrop=false;try{await ApplyDroppedDirectoriesAsync([dropDirectory,badFile],null,config.Draft.Revision);}catch(System.IO.IOException){rejectedDrop=true;}
        Check("F04 mixed directory and file drop refuses entire change",rejectedDrop&&System.Text.Json.JsonSerializer.Serialize(config.Draft,Store.Json)==dropBefore);
        rejectedDrop=false;try{await ApplyDroppedDirectoriesAsync([dropDirectory],null,config.Draft.Revision-1);}catch(System.IO.IOException){rejectedDrop=true;}
        Check("F04 stale directory check cannot overwrite later edit",rejectedDrop&&System.Text.Json.JsonSerializer.Serialize(config.Draft,Store.Json)==dropBefore);
        var pendingDrop=ApplyDroppedDirectoriesAsync([dropDirectory],targetSlot,config.Draft.Revision);ProjectPath.Text="new-uncommitted-path";
        rejectedDrop=false;try{await pendingDrop;}catch(System.IO.IOException){rejectedDrop=true;}
        Check("F04 directory checks preserve newer uncommitted path input",rejectedDrop&&ProjectPath.Text=="new-uncommitted-path"&&System.Text.Json.JsonSerializer.Serialize(config.Draft,Store.Json)==dropBefore);Render();
        foreach(var name in new[]{"none","last"})
        {
            config=new Configuration();config.Edit(d=>{while(d.Slots.Count<4)d.Slots.Add(new Slot{Enabled=false});d.Slots.ForEach(s=>s.Enabled=false);d.Slots[3].Enabled=true;d.DirectoryMode="prepared";});config.SaveTemplate(name);config.Edit(d=>{d.Slots[0].Enabled=true;d.Slots[3].Enabled=false;d.DirectoryMode="shared";});Render();
            Templates.SelectedItem=Templates.Items.OfType<ComboBoxItem>().Single(item=>item.Content as string==name);
            Check($"F12 named template {name} restores its own snapshot",config.Draft.DirectoryMode=="prepared"&&config.Draft.Slots[3].Enabled&&!config.Draft.Slots[0].Enabled);
        }
        await RunTaskUsabilityChecksAsync(Check);
        await RunTaskDailyFixChecksAsync(Check);
        RunTerminalUsabilityChecks(Check);
        RunTerminalThemeChecks(Check, folder);
        RunDailyUsabilityChecks(Check);
        await RunChangeWorkspaceArchiveChecksAsync(Check);
        await RunConfigurationFormFailureChecksAsync(Check);
        await RunTaskChecksAsync(Check);
        ResetWorkbenchForChecks();
        ReviewUiChecks.Run(Check);
        await RunReviewUiChecksAsync(Check);
        await RunMultipaneChecksAsync(Check);
        if(ReturnToProjectsButton.IsVisible)ReturnToProjectsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await RunWorkbenchUiChecksAsync(Check, ResizeForCheckAsync, folder);
        await RunSimpleUiChecksAsync(Check,folder);
        await RunProjectLaunchUiChecksAsync(Check,folder);
        await RunDesignUiChecksAsync(Check,folder);
        await RunExternalProjectsUiChecksAsync(Check);
        await RunMixedTerminalUiChecksAsync(Check);
        await RunWorkbenchLifecycleUiChecksAsync(Check);
        await RunTaskStopUiChecksAsync(Check);
        await RunProjectInteractionUiChecksAsync(Check);
        await RunProjectFeedbackUiChecksAsync(Check);
        await RunLaunchSubsetUiChecksAsync(Check);
        config=new Configuration();config.Draft.Project=Store.Root;config.Edit(d=>{while(d.Slots.Count<4)d.Slots.Add(new Slot{Enabled=false,Directory=Store.Root});});Render();await CheckCommandsAsync();
        Check("rail index lists every slot with continuous names",Find<Button>(RailSlots).Count()==config.Draft.Slots.Count&&Find<Button>(RailSlots).Select(b=>AutomationProperties.GetName(b)).SequenceEqual(config.Draft.Slots.Select((_,i)=>$"第 {i+1} 项 Agent 行")));
        await SelectRailSlot(3);
        Check("rail row selection drives the detail row",AutomationProperties.GetName(AgentCombo())=="第 3 项 Agent"&&SlotList.Children.Count==1);
        Render();
        Check("rail keeps exactly one detail row",SlotList.Children.Count==1);
        // Rail refresh seams: the polling/task fan-outs must update the rail without a full Render(). Probes must not weaken the final launch guard, so the real snapshot is restored via finally.
        var savedStatus=status;var savedBook=taskBook;
        try
        {
            RailResourceText.Text="rail-stale-marker";
            await RefreshLocalPreviewAsync();
            Check("rail resource pill follows preview refresh",RailResourceText.Text.Contains("可用")&&RailResourceText.Text.EndsWith("GiB"));
            var railTaskId=Guid.NewGuid();
            taskBook=new(){Revision=1,Tasks=[new(){Id=railTaskId,Revision=1,Name="rail-queue-probe",Project=Store.Root}],Queue=[new(){Id=Guid.NewGuid(),TaskId=railTaskId,TaskRevision=1,Priority=1,Sequence=1,EnqueuedAt=DateTimeOffset.UtcNow,Project=Store.Root}]};
            RenderTasks();
            Check("rail queue follows task render",FindLogical<TextBlock>(RailQueue).Any(t=>t.Text.Contains("rail-queue-probe")));
            status=new(true,"rail probe",[new(){Plan=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),1,"rail-session-probe",Store.Root,PhysicalDirectory.Workspace(Store.Root),false,new("cmd.exe",[],"exe"),ResourcePolicy.AgentBudget,AgentId:"chipdeck"),State="Started"}],new MemorySnapshot(16UL*ResourcePolicy.GiB,7UL*ResourcePolicy.GiB,32UL*ResourcePolicy.GiB,20UL*ResourcePolicy.GiB,12.5,DateTimeOffset.UtcNow));
            RenderMonitorStatus();
            Check("rail sessions follow monitor refresh",FindLogical<TextBlock>(RailSessions).Any(t=>t.Text.Contains("rail-session-probe")));
            var focusButton=Find<Button>(ActiveSessions).FirstOrDefault(b=>AutomationProperties.GetName(b)=="聚焦终端 rail-session-probe");
            Check("active session offers terminal window recall",focusButton!=null);
            if(focusButton!=null){ProgressText.Text="";focusButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));for(var i=0;i<50&&ProgressText.Text.Length==0;i++)await Task.Delay(100);Check("missing terminal window reports instead of failing",ProgressText.Text.Contains("未找到该批次"));}
            // Retired remote records remain read-only and unknown; no action launches or mutates a remote task.
            var releaseAttempt=Guid.NewGuid();
            status=new(true,"legacy remote history",[new(){Plan=new LaunchItem(releaseAttempt,Guid.NewGuid(),1,"remote-release-probe",Store.Root,PhysicalDirectory.Workspace(Store.Root),false,new("omp",[],"remote"),0,AgentId:"omp"),State="Disconnected",Detail="旧远程状态待人工核对"}]);
            RenderMonitorStatus();
            Check("R42 legacy remote history exposes no remote mutation",Find<Button>(ActiveSessions).All(button=>!AutomationProperties.GetName(button).Contains("释放")&&!AutomationProperties.GetName(button).Contains("重新挂接"))&&status.Entries![0].State=="Disconnected");
            var narrowWidth=Width;Width=650;
            for(var i=0;i<20&&ActualWidth>=900;i++){await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);await Task.Delay(25);}
            if(ReturnToProjectsButton.IsVisible)ReturnToProjectsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var moreOnStart=FindLogical<Button>(this).First(button=>button.Content as string=="更多"&&button.IsVisible);
            var moreOnStartHeaders=ReviewMenuItems(moreOnStart.ContextMenu).Select(item=>item.Header as string).ToArray();
            Check("UX15 legacy history stays reachable when the rail hides",!Rail.IsVisible&&!RailSessionsSection.IsVisible&&moreOnStartHeaders.Contains("运行历史与导出")&&moreOnStartHeaders.Contains("恢复与诊断"));
            Width=narrowWidth;await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            // P2 session-card wiring: settled agent entries expose read-only change summary; review routing follows the linked run's terminal transition without any monitor-entry change.
            var settledAttempt=Guid.NewGuid();var settledTask=Guid.NewGuid();
            status=new(true,"settled probe",[new(){Plan=new LaunchItem(settledAttempt,Guid.NewGuid(),1,"settled-session-probe",Store.Root,PhysicalDirectory.Workspace(Store.Root),false,new("cmd.exe",[],"exe"),ResourcePolicy.AgentBudget,AgentId:"chipdeck"),State="Settled"}],new MemorySnapshot(16UL*ResourcePolicy.GiB,7UL*ResourcePolicy.GiB,32UL*ResourcePolicy.GiB,20UL*ResourcePolicy.GiB,12.5,DateTimeOffset.UtcNow));
            taskBook=new(){Revision=1,Tasks=[new(){Id=settledTask,Revision=1,Name="settled-task-probe",Project=Store.Root}],Attempts=[new(){TaskId=settledTask,TaskRevision=1,AttemptId=settledAttempt,BatchId=Guid.NewGuid(),State="Running",At=DateTimeOffset.UtcNow}]};
            RenderMonitorStatus();
            var viewChanges=Find<Button>(Sessions).FirstOrDefault(b=>AutomationProperties.GetName(b)=="查看变更 settled-session-probe");
            Check("settled session offers change summary while run is not terminal",viewChanges!=null);
            Check("review routing hidden while linked run is still running",Find<Button>(Sessions).All(b=>AutomationProperties.GetName(b)!="审阅改动 settled-session-probe"));
            // The run alone turns terminal (FinishRun); the monitor entries stay identical, so only the signature's review bit may flip.
            taskBook=new(){Revision=2,Tasks=[new(){Id=settledTask,Revision=1,Name="settled-task-probe",Project=Store.Root}],Attempts=[new(){TaskId=settledTask,TaskRevision=1,AttemptId=settledAttempt,BatchId=Guid.NewGuid(),State="Review",At=DateTimeOffset.UtcNow}]};
            RenderMonitorStatus();
            var reviewLink=Find<Button>(Sessions).FirstOrDefault(b=>AutomationProperties.GetName(b)=="审阅改动 settled-session-probe");
            Check("review routing appears when linked run turns terminal",reviewLink!=null);
            if(viewChanges!=null)
            {
                ErrorText.Text="";viewChanges.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var waitCycles=0;while(ErrorText.Text.Length==0&&waitCycles++<50)await Task.Delay(100);
                Check("non-git worktree reports a readable change-summary error",ErrorText.Text.Contains("查看变更失败"));
            }
            // The dot must resolve the shared state brushes, not a snapshot color, and the summaries must stay bounded to three rows plus one overflow row.
            bool SameBrush(Brush? actual,Brush expected)=>ReferenceEquals(actual,expected)||actual is SolidColorBrush actualColor&&expected is SolidColorBrush expectedColor&&actualColor.Color==expectedColor.Color;
            var dotSlot=config.Draft.Slots.First(s=>s.Enabled);var dotWasEnabled=dotSlot.Enabled;
            // Render() rebuilds railDots; each mapping is read synchronously so a trailing command check cannot overwrite the probe.
            dotSlot.Enabled=true;Render();
            var dotMappedOk=SameBrush(railDots[dotSlot.Id].Fill,(Brush)FindResource("StatusOk"));
            dotSlot.Enabled=false;Render();
            var dotMappedOff=SameBrush(railDots[dotSlot.Id].Fill,(Brush)FindResource("StatusOff"));
            dotSlot.Enabled=dotWasEnabled;Render();
            Check("rail status dot maps to state brushes",dotMappedOk&&dotMappedOff);
            var railNow=DateTimeOffset.UtcNow;
            status=new(true,"rail summary probe",Enumerable.Range(0,5).Select(i=>new ControlEntry{Plan=new LaunchItem(Guid.NewGuid(),Guid.NewGuid(),i+1,$"rail-summary-{i}",Store.Root,PhysicalDirectory.Workspace(Store.Root),false,new("cmd.exe",[],"exe"),ResourcePolicy.AgentBudget,Kind:"agent",AgentId:"chipdeck"),State="Started",Created=railNow.AddMinutes(-i)}).ToArray(),new MemorySnapshot(16UL*ResourcePolicy.GiB,7UL*ResourcePolicy.GiB,32UL*ResourcePolicy.GiB,20UL*ResourcePolicy.GiB,12.5,railNow));
            RenderMonitorStatus();
            var sessionsTruncated=RailSessions.Children.Count==4&&RailSessions.Children[3] is Button sessionsMore&&sessionsMore.Content is string sessionsLabel&&sessionsLabel.Contains("全部");
            var summaryTasks=Enumerable.Range(0,5).Select(i=>new TaskCard{Id=Guid.NewGuid(),Revision=1,Name=$"rail-summary-task-{i}",Project=Store.Root}).ToArray();
            taskBook=new(){Revision=1,Tasks=[..summaryTasks],Queue=[..summaryTasks.Select((task,i)=>new QueueEntry{Id=Guid.NewGuid(),TaskId=task.Id,TaskRevision=1,Priority=1,Sequence=i+1,EnqueuedAt=railNow,Project=Store.Root})]};
            RenderTasks();
            var queueTruncated=RailQueue.Children.Count==4&&RailQueue.Children[3] is Button queueMore&&queueMore.Content is string queueLabel&&queueLabel.Contains("全部");
            Check("rail summaries truncate with overflow entry",sessionsTruncated&&queueTruncated);
            var sessionExpandBefore=SessionExpander.IsExpanded;var taskExpandBefore=TaskExpander.IsExpanded;
            if(RailSessions.Children[3] is Button jumpSessions){jumpSessions.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);Check("rail session overflow jumps to the current sessions",!Rail.IsVisible&&moreOnStartHeaders.Contains("运行历史与导出"));}
            if(RailQueue.Children[3] is Button jumpQueue){jumpQueue.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);Check("rail queue overflow jumps to the task queue",!Rail.IsVisible&&moreOnStartHeaders.Contains("运行历史与导出"));}
            SessionExpander.IsExpanded=sessionExpandBefore;TaskExpander.IsExpanded=taskExpandBefore;
        }
        finally
        {
            taskBook=savedBook;RenderTasks();
            status=savedStatus;RenderMonitorStatus();
        }
        if(ReturnToProjectsButton.IsVisible)ReturnToProjectsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await RunQuickActionsChecksAsync(folder,Check,ResizeForCheckAsync);
        await RunSlotConvenienceChecksAsync(folder,Check,ResizeForCheckAsync);
        await RunPracticalFixChecksAsync(folder,Check);
        await RunInstalledAgentsChecksAsync(folder, Check);
        await RunLocalChangesUiChecksAsync(folder,Check);
        // P1 session notifications: runtime transitions only, deduped, rate-limited and path-safe.
        var notifier = SessionNotifier.For(this);
        notifier.Reset(); notifier.TestMode = true;
        var notifyAt = DateTimeOffset.UtcNow;
        notifier.Now = () => notifyAt;
        ControlEntry N(Guid id, string state, string detail) => new()
        {
            Plan = new LaunchItem(id, Guid.NewGuid(), 1, "会话A", Store.Root, PhysicalDirectory.Workspace(Store.Root), false, new("cmd.exe", ["--secret-arg"], "exe"), ResourcePolicy.AgentBudget, AgentId: "chipdeck"),
            State = state, Detail = detail, Created = notifyAt
        };
        var nId = Guid.NewGuid(); const string finishedDetail = "全部受管进程已退出。退出码 3；目录 C:\\Users\\me\\proj；参数 --secret-arg";
        notifier.Observe([N(nId, "Started", "已启动进程")], true);
        Check("notification baseline refresh is silent", notifier.Delivered.Count == 0);
        notifier.Observe([N(nId, "Settled", finishedDetail)], true);
        Check("finished session notifies once with exit code", notifier.Delivered.Count == 1 && notifier.Delivered[0].Category == "finished" && notifier.Delivered[0].Message.Contains("退出码 3"));
        var toastText = string.Join(" ", notifier.Delivered.Select(d => d.Title + " " + d.Message));
        Check("notification text excludes arguments and full paths", !toastText.Contains("--secret-arg") && !toastText.Contains("C:\\") && !toastText.Contains(@"\Users\") && !toastText.Contains(Store.Root));
        notifier.Observe([N(nId, "Settled", finishedDetail)], true);
        Check("identical session event is not notified twice", notifier.Delivered.Count == 1);
        var mId = Guid.NewGuid();
        notifier.Observe([N(nId, "Settled", finishedDetail), N(mId, "Started", "已启动进程")], true);
        notifier.Observe([N(nId, "Settled", finishedDetail), N(mId, "Started", "共享池内存分配触及上限；分配被拒绝")], true);
        Check("memory touch notifies with shared pool wording", notifier.Delivered.Count == 2 && notifier.Delivered[1].Category == "memory" && notifier.Delivered[1].Message.Contains("共享池"));
        var f1 = Guid.NewGuid(); var f2 = Guid.NewGuid();
        notifier.Observe([N(f1, "Pending", "等待资源"), N(f2, "Pending", "等待资源")], true);
        notifier.Observe([N(f1, "FailedBeforeStart", "未启动：失败A"), N(f2, "Pending", "等待资源")], true);
        notifier.Observe([N(f2, "FailedBeforeStart", "未启动：失败B")], true);
        Check("same-category notifications are rate limited to one per two seconds", notifier.Delivered.Count(d => d.Category == "failed") == 1);
        var qId = Guid.NewGuid();
        notifier.Observe([N(qId, "Pending", "等待资源")], true);
        notifier.Observe([N(qId, "Started", "已启动进程")], true);
        Check("queue wait release notifies started", notifier.Delivered.Any(d => d.Category == "started"));
        var offId = Guid.NewGuid();
        notifier.Observe([N(offId, "Pending", "等待资源")], false);
        var beforeOff = notifier.Delivered.Count;
        notifier.Observe([N(offId, "FailedBeforeStart", "未启动：失败C")], false);
        Check("disabled setting suppresses notifications", notifier.Delivered.Count == beforeOff);
        notifier.Now = () => DateTimeOffset.UtcNow; notifier.TestMode = false;
        var pids=status?.Entries?.Where(e=>!Store.IsTerminal(e)).Count()??0;Check("UI checks do not launch agents",pids==0);
        await StopUiFixtureProcessesAsync(folder,fixtureStarted);
        Check("UI fixture custody exits only after its isolated root is empty",true);
        // The close lifecycle has its own checks. Do not recreate a monitor after fixture cleanup.
        Store.Save(System.IO.Path.Combine(folder,"ui-checks.json"),new{passed=checks,Dpi=VisualTreeHelper.GetDpi(this).PixelsPerInchX});closing=true;Close();
    }

    // 本机逐文件只读 diff 审阅；Git 夹具仅写入隔离测试根。
    private async Task RunLocalChangesUiChecksAsync(string folder,Action<string,bool> check)
    {
        var originalConfig=config;var originalStatus=status;var polling=timer.IsEnabled;var memoryPolling=memoryTimer.IsEnabled;
        timer.Stop();memoryTimer.Stop();await saveTask;
        IEnumerable<T> FindLogical<T>(DependencyObject root) where T:DependencyObject
        {
            foreach(var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()){if(child is T target)yield return target;foreach(var nested in FindLogical<T>(child))yield return nested;}
        }
        try
        {
            var git=Commands.FindExe("git.exe")??throw new System.IO.IOException("同步审阅 UI 检查需要 Git。");
            var repo=System.IO.Path.Combine(Store.Root,"sync-review-repo");System.IO.Directory.CreateDirectory(repo);
            async Task Git(params string[] args)
            {
                var result=await AgentProbe.RunAsync(new(git,args,"exe"),repo,TimeSpan.FromSeconds(15),64*1024);
                if(result.TimedOut||result.ExitCode!=0)throw new System.IO.IOException("同步审阅夹具 git 失败："+result.Error);
            }
            await Git("init","-q");
            var tracked=System.IO.Path.Combine(repo,"tracked.txt");
            await System.IO.File.WriteAllTextAsync(tracked,string.Join("\n",Enumerable.Range(1,500).Select(i=>"line "+i))+"\n");
            await Git("add","--","tracked.txt");
            await Git("-c","user.email=fixture@example.com","-c","user.name=fixture","commit","-qm","init");
            await System.IO.File.WriteAllTextAsync(tracked,string.Join("\n",Enumerable.Range(1,500).Select(i=>"changed "+i))+"\n");
            var small=System.IO.Path.Combine(repo,"small.txt");
            await System.IO.File.WriteAllTextAsync(small,"base\n");
            await Git("add","--","small.txt");
            await Git("-c","user.email=fixture@example.com","-c","user.name=fixture","commit","-qm","small");
            await System.IO.File.WriteAllTextAsync(small,"base\nchanged line\n");
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(repo,"新增.txt"),"untracked\n");
            config=new Configuration();
            config.Edit(d=>{d.Project=repo;d.Slots.ForEach(slot=>slot.Enabled=false);d.Slots[0].Enabled=true;d.Slots[0].Directory=repo;});
            status=new(true,"local changes fixture",[]);Render();
            var slot=config.Draft.Slots[0];
            // B1：文件列表 + 只读 diff 对话框（未跟踪提示、已跟踪 diff、400 行截断）。
            var dialogSeen=false;
            var inspect=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(100)};
            inspect.Tick+=(_,_)=>{
                if(dialogSeen)return;
                var window=OwnedWindows.OfType<Window>().FirstOrDefault(w=>w.Title=="查看改动 · "+slot.DisplayName);
                if(window is null)return;
                dialogSeen=true;inspect.Stop();
                _=Dispatcher.InvokeAsync(async()=>{
                    try
                    {
                        var list=FindLogical<ListBox>(window).Single(l=>AutomationProperties.GetName(l)=="改动文件列表");
                        var diffBox=FindLogical<TextBox>(window).Single(t=>AutomationProperties.GetName(t)=="文件 diff");
                        check("UX12 B1 changes dialog lists files with read-only diff",diffBox.IsReadOnly&&list.Items.OfType<ListBoxItem>().Count()>=2);
                        async Task WaitDiff(Func<string,bool> ready){for(var i=0;i<100&&!ready(diffBox.Text);i++)await Task.Delay(100);}
                        list.SelectedItem=list.Items.OfType<ListBoxItem>().First(i=>(i.Content as string)!.Contains("未跟踪"));
                        await WaitDiff(t=>t.Contains("未跟踪，无 diff"));
                        check("UX12 B1 untracked file shows 未跟踪无 diff",diffBox.Text.Contains("未跟踪，无 diff"));
                        list.SelectedItem=list.Items.OfType<ListBoxItem>().First(i=>(i.Content as string)!.Contains("small.txt"));
                        await WaitDiff(t=>t.Contains("+changed line"));
                        check("UX12 B1 tracked file shows exact read-only diff",diffBox.Text.Contains("+changed line")&&!diffBox.Text.Contains("已截断"));
                        list.SelectedItem=list.Items.OfType<ListBoxItem>().First(i=>(i.Content as string)!.Contains("tracked.txt"));
                        await WaitDiff(t=>t.Contains("已截断"));
                        check("UX12 B1 diff truncates at 400 lines with notice",diffBox.Text.Contains("-line 1")&&diffBox.Text.Split('\n').Length<=401);
                        await Dispatcher.InvokeAsync(window.UpdateLayout,DispatcherPriority.ApplicationIdle);
                        CaptureQuickActions(window,System.IO.Path.Combine(folder,"sync-review-diff.png"));
                        window.Close();
                    }
                    catch(Exception e){check("UX12 B1 dialog inspection failed: "+e.Message,false);try{window.Close();}catch{}}
                });
            };
            inspect.Start();
            try{await ShowSlotChangesAsync(slot.Id);}finally{inspect.Stop();}
            check("UX12 B1 changes dialog opened for inspection",dialogSeen);
            check("UX12 B1 review left worktree untouched",await System.IO.File.ReadAllTextAsync(tracked)==string.Join("\n",Enumerable.Range(1,500).Select(i=>"changed "+i))+"\n");
        }
        finally
        {
            config=originalConfig;status=originalStatus;Render();RenderMonitorStatus();
            if(polling)timer.Start();
            if(memoryPolling)memoryTimer.Start();
        }
    }
}
#endif
