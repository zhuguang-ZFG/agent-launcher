#if INTEGRATION_TESTS
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private static void RaiseTerminalWheel(TerminalCard card, int delta) =>
        card.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta)
            { RoutedEvent = Mouse.MouseWheelEvent });

    private static void CheckTerminalMouseWheel(Action<string, bool> check)
    {
        var card = new TerminalCard();
        var parent = new Border { Child = card };
        var bubbled = 0;
        parent.MouseWheel += (_, _) => bubbled++;
        TerminalReadRequest? request = null;
        card.ReadRequested += value => request = value;
        void Wheel(int delta) => RaiseTerminalWheel(card, delta);

        var screen = new TerminalScreen(20, 4);
        card.Show(screen.Snapshot());
        Wheel(-120);
        check("ET08 无终端历史时滚轮可传到外层工作台", bubbled == 1 && request is null);

        for (var line = 0; line < 12; line++) screen.Feed($"line-{line:D2}\r\n");
        card.Show(screen.Snapshot());
        Wheel(120);
        check("ET08 滚轮向上请求已滚出的终端历史",
            bubbled == 1 && request?.TopLine == card.HistoryLines - 3
            && card.ShowReadback(screen.Readback(request!)) && card.ViewportText.Contains("line-06"));
        Wheel(-120);
        check("ET08 滚轮向下可退出回看并恢复实时画面", bubbled == 1 && !card.IsReadingHistory);
        card.ScrollTo(card.FirstLine);
        var oldest = request;
        Wheel(120);
        check("ET08 到达最旧行后滚轮可传到外层工作台", bubbled == 2 && ReferenceEquals(request, oldest));

        card.ReturnToLive();
        screen.Feed("\u001b[?1000h\u001b[?1006h");
        card.Show(screen.Snapshot());
        byte[]? sent = null;
        card.Input += bytes => sent = bytes;
        Wheel(120);
        check("ET28 实时 TUI 仍可收到鼠标滚轮",
            bubbled == 2 && !card.IsReadingHistory && sent is not null
            && Encoding.ASCII.GetString(sent).StartsWith("\u001b[<64;", StringComparison.Ordinal));
    }

    private void RunTerminalUsabilityChecks(Action<string,bool> check)
    {
        CheckTerminalMouseWheel(check);
        RunTerminalCellGeometryChecks(check);
        var screen=new TerminalScreen(20,4);
        for(var i=0;i<12;i++)screen.Feed($"line-{i:D2}\r\n");
        var card=new TerminalCard();card.Show(screen.Snapshot());
        TerminalReadRequest? request=null;card.ReadRequested+=value=>request=value;
        card.ScrollTo(0);
        check("ET08 终端回看仅请求一屏历史",request is {TopLine:0}&&card.IsReadingHistory);
        var page=screen.Readback(request!);card.ShowReadback(page);
        check("ET08 终端显示已滚出屏幕的历史",card.ViewportText.StartsWith("line-00",StringComparison.Ordinal));
        card.Select(0,7);
        check("ET01 终端选择能复制历史文本",card.SelectionText=="line-00");
        card.Find("line-05");card.ShowReadback(screen.Readback(request!));
        check("ET08 终端搜索定位并可读匹配行",card.ViewportText.StartsWith("line-05",StringComparison.Ordinal)&&card.SearchStatus?.Contains("找到")==true);
        var obsolete=screen.Readback(request!);card.ReturnToLive();
        check("ET12 返回实时后丢弃迟到的历史响应",!card.ShowReadback(obsolete)&&!card.IsReadingHistory);
        var sent=new List<byte[]>();card.Input+=sent.Add;
        check("ET09 未确认多行粘贴不发送任何字节",!card.Paste("one\ntwo")&&sent.Count==0);
        check("ET09 确认后整段发送多行并过滤终端控制",card.Paste("one\n\u001b[31mtwo",true)&&sent.Count==1&&Encoding.UTF8.GetString(sent[0])=="one\rtwo");
        screen.Feed("\u001b[?2004h");card.Show(screen.Snapshot());
        check("ET09 协商后粘贴使用 bracketed paste",card.Paste("one\n\u001b[201~two")&&Encoding.UTF8.GetString(sent[^1])=="\u001b[200~one\ntwo\u001b[201~");
        screen.Feed("\u001b[?2004l");card.Show(screen.Snapshot());var before=sent.Count;
        check("ET09 关闭协商后恢复多行确认保护",!card.Paste("one\ntwo")&&sent.Count==before);

        var copies=0;var pastes=0;var searches=0;
        card.CopyRequested+=()=>copies++;
        card.PasteRequested+=()=>pastes++;
        card.SearchRequested+=()=>searches++;
        check("ET25 中文输入法 Key.ImeProcessed 解包真实按键",
            TerminalCard.ResolveEffectiveKey(Key.ImeProcessed,Key.V,Key.None)==Key.V
            &&TerminalCard.ResolveEffectiveKey(Key.System,Key.None,Key.F10)==Key.F10);
        check("ET25 中文输入法下 Ctrl+V / Ctrl+F / Ctrl+C 仍正常响应",
            card.HandleKeyCommand(Key.ImeProcessed,Key.V,Key.None,ModifierKeys.Control)&&pastes==1
            &&card.HandleKeyCommand(Key.ImeProcessed,Key.F,Key.None,ModifierKeys.Control)&&searches==1
            &&card.HandleKeyCommand(Key.ImeProcessed,Key.C,Key.None,ModifierKeys.Control)&&sent[^1].SequenceEqual(TerminalInput.Interrupt()));
        card.Select(0,4);
        check("ET25 中文输入法下有选区 Ctrl+C 与经典 Ctrl+Insert/Shift+Insert/Ctrl+Shift+V/Ctrl+Shift+A",
            card.HandleKeyCommand(Key.ImeProcessed,Key.C,Key.None,ModifierKeys.Control)&&copies==1
            &&card.HandleKeyCommand(Key.Insert,Key.None,Key.None,ModifierKeys.Control)&&copies==2
            &&card.HandleKeyCommand(Key.Insert,Key.None,Key.None,ModifierKeys.Shift)&&pastes==2
            &&card.HandleKeyCommand(Key.V,Key.None,Key.None,ModifierKeys.Control|ModifierKeys.Shift)&&pastes==3
            &&card.HandleKeyCommand(Key.A,Key.None,Key.None,ModifierKeys.Control|ModifierKeys.Shift)&&card.HasSelection&&card.SelectionText.Contains("line-"));

        var uxScreen=new TerminalScreen(40,4);
        uxScreen.Feed("cd D:\\Users\\pj\\demo && 中文输出\r\n第二行整行\r\n访问 https://example.com/path(1). 结束");
        var uxCard=new TerminalCard();uxCard.Show(uxScreen.Snapshot());
        var uxCopies=0;var uxPastes=0;var uxSent=new List<byte[]>();
        uxCard.CopyRequested+=()=>uxCopies++;uxCard.PasteRequested+=()=>uxPastes++;uxCard.Input+=uxSent.Add;
        uxCard.SelectWordAt(new Point(6*TerminalCard.CellWidth+2,4));
        var wordOk=uxCard.SelectionText=="D:\\Users\\pj\\demo";
        uxCard.SelectLineAt(new Point(2*TerminalCard.CellWidth,TerminalCard.CellHeight+4));
        var lineOk=uxCard.SelectionText=="第二行整行";
        var rightCopy=uxCard.HandleRightClick(new Point(10,10),ModifierKeys.None)&&uxCopies==1&&!uxCard.HasSelection;
        var rightPaste=uxCard.HandleRightClick(new Point(10,10),ModifierKeys.None)&&uxPastes==1;
        var shiftMenu=!uxCard.HandleRightClick(new Point(10,10),ModifierKeys.Shift)&&uxCopies==1&&uxPastes==1;
        check("ET26 双击选词、三击选行与经典右键复制粘贴（Shift+右键保留菜单）",wordOk&&lineOk&&rightCopy&&rightPaste&&shiftMenu);

        var styleScreen=new TerminalScreen(20,2);
        styleScreen.Feed("\u001b[4;7;38;2;20;40;60;48;5;208mX\u001b[0;2;38;2;100;200;50mY");
        var styleCard=new TerminalCard();styleCard.Show(styleScreen.Snapshot());
        var (fgX,bgX)=uxCard.ResolveCellBrushesForTest(styleScreen.CellAt(0,0));
        var (fgY,_)=uxCard.ResolveCellBrushesForTest(styleScreen.CellAt(1,0));
        check("ET27 真彩色、256色、反显与暗淡画刷解析正确",
            fgX is SolidColorBrush {Color:{R:255,G:135,B:0}}
            &&bgX is SolidColorBrush {Color:{R:20,G:40,B:60}}
            &&fgY is SolidColorBrush {Color:{R:<100,G:<200}});

        uxCard.UpdateHoveredLink(new Point(7*TerminalCard.CellWidth+2,2*TerminalCard.CellHeight+4),ModifierKeys.None);
        var urlOk=uxCard.HoveredLink is {Kind:TerminalLinkKind.ExternalUrl,Target:"https://example.com/path(1)"};
        uxScreen.Feed("\u001b[?1000h\u001b[?1006h");uxCard.Show(uxScreen.Snapshot());
        var forwardOk=uxCard.ShouldForwardMouseToPty(ModifierKeys.None)&&!uxCard.ShouldForwardMouseToPty(ModifierKeys.Shift)
            &&uxCard.ForwardMouseButton(TerminalMouseButton.Left,TerminalMouseAction.Press,new Point(16,20),ModifierKeys.None)
            &&Encoding.ASCII.GetString(uxSent[^1])=="\u001b[<0;3;2M";
        check("ET28 URL 悬停识别与 TUI 鼠标转发及 Shift 本地逃逸",urlOk&&forwardOk);

        var linkDir = Directory.CreateDirectory(Path.Combine(Store.Root, "pw04-files")).FullName;
        var sourceFile = Path.Combine(linkDir, "work notes.txt");
        File.WriteAllText(sourceFile, "");
        var linkScreen = new TerminalScreen(40, 4);
        linkScreen.Feed("\"work notes.txt\":12:3: message");
        var linkCard = new TerminalCard { ResolveLocalPath = token => ResolveTerminalPath(linkDir, token) };
        linkCard.Show(linkScreen.Snapshot());
        linkCard.UpdateHoveredLink(new Point(6 * TerminalCard.CellWidth, 4), ModifierKeys.Control);
        check("PW04 Ctrl 悬停识别带空格的相对文件及行列并忽略网络路径",
            linkCard.HoveredLink is { Kind: TerminalLinkKind.LocalPath, Line: 12, Column: 3 } local && local.Target == sourceFile
            && ResolveTerminalPath(linkDir, "absent.txt") is null && ResolveTerminalPath(linkDir, @"\\server\share\a.txt") is null);

        var zoomCard=new TerminalCard();
        var zoomEvents=0;var attentionEvents=0;var interactedEvents=0;
        zoomCard.ZoomChanged+=()=>zoomEvents++;
        zoomCard.AttentionSignaled+=()=>attentionEvents++;
        zoomCard.UserInteracted+=()=>interactedEvents++;
        var attnScreen=new TerminalScreen(20,4);
        zoomCard.Show(attnScreen.Snapshot());
        attnScreen.Feed("\x07");
        zoomCard.Show(attnScreen.Snapshot());
        var zoomInOk=zoomCard.HandleKeyCommand(Key.OemPlus,Key.None,Key.None,ModifierKeys.Control)&&zoomCard.ZoomPercent==110&&zoomCard.CurrentCellWidth>TerminalCard.CellWidth;
        zoomCard.SetZoomPercent(500);
        var clampMaxOk=zoomCard.ZoomPercent==200;
        zoomCard.SetZoomPercent(20);
        var clampMinOk=zoomCard.ZoomPercent==75;
        var zoomResetOk=zoomCard.HandleKeyCommand(Key.D0,Key.None,Key.None,ModifierKeys.Control)&&zoomCard.ZoomPercent==100&&zoomCard.CurrentCellWidth==TerminalCard.CellWidth&&zoomCard.CurrentCellHeight==TerminalCard.CellHeight;
        var clearSent=new List<byte[]>();zoomCard.Input+=clearSent.Add;
        zoomCard.ClearScreen();
        check("ET29 终端字号缩放 (75%-200%)、一键清屏与待确认信号回调",
            zoomInOk&&clampMaxOk&&clampMinOk&&zoomResetOk&&zoomEvents>=4&&attentionEvents==1&&clearSent.Count==1&&clearSent[0].SequenceEqual(new byte[]{0x0C})&&interactedEvents>=1);

        var tuiScreen=new TerminalScreen(20,5);
        tuiScreen.Feed("HDR\r\n甲乙丙丁\r\nl2\r\nl3\r\nFTR\u001b[2;4r\u001b[2;2H\u001b[2@\u001b[3;9mXY\u001b[0m");
        var tuiCard=new TerminalCard();
        var tuiKeys=new List<byte[]>();tuiCard.Input+=tuiKeys.Add;
        var shownOk=tuiCard.Show(tuiScreen.Snapshot());
        var altEnterOk=tuiCard.HandleKeyCommand(Key.System,Key.None,Key.Enter,ModifierKeys.Alt)&&tuiKeys[^1].SequenceEqual(new byte[]{0x1B,0x0D});
        var altWordOk=tuiCard.HandleKeyCommand(Key.System,Key.None,Key.B,ModifierKeys.Alt)&&tuiKeys[^1].SequenceEqual(new byte[]{0x1B,(byte)'b'});
        var altF4Passthrough=!tuiCard.HandleKeyCommand(Key.System,Key.None,Key.F4,ModifierKeys.Alt);
        var f5Ok=tuiCard.HandleKeyCommand(Key.F5,Key.None,Key.None,ModifierKeys.None)&&Encoding.ASCII.GetString(tuiKeys[^1])=="\u001b[15~";
        check("ET36 TUI 滚动区宽字符快照渲染、斜体删除线样式与 Alt/Fn 快捷键转发（保留 Alt+F4）",
            shownOk&&tuiScreen.CellAt(1,1).HasStyle(TerminalStyle.Italic)&&tuiScreen.CellAt(1,1).HasStyle(TerminalStyle.Strikethrough)
            &&altEnterOk&&altWordOk&&altF4Passthrough&&f5Ok);
    }

    private static void RaisePaneFileDrop(UIElement target, string[] files)
    {
        var data = new DataObject(DataFormats.FileDrop, files);
        // WPF creates drag arguments inside OLE and has no public constructor for routed-event checks.
        foreach (var routedEvent in new[] {DragDrop.PreviewDragOverEvent, DragDrop.PreviewDropEvent})
        {
            var drag = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
                [data, DragDropKeyStates.None, DragDropEffects.Copy, target, new Point(1, 1)], null)!;
            drag.RoutedEvent = routedEvent;
            target.RaiseEvent(drag);
            if (!drag.Handled || drag.Effects != DragDropEffects.Copy)
                throw new IOException("PW01 文件拖放未在窗格内处理。");
        }
    }

    private async Task CheckPanePasteAsync(PaneView view, Func<string> screenText, Func<Func<bool>, string, Task> waitFor)
    {
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] {3, 5, 7, 255}, 4);
        var data = new DataObject();
        data.SetData(DataFormats.Bitmap, image);
        data.SetData(DataFormats.FileDrop, new[] {@"C:\PW01 file.cs"});
        data.SetData(DataFormats.UnicodeText, "PW01text");
        var dir = Path.Combine(Store.Root, "paste images");

        await PasteClipboardDataAsync(view, data, dir);
        await view.Client!.SendInputAsync(new byte[] {13}, default);
        await waitFor(() => screenText().Contains("ACK PW01text"), "PW01 文本没有优先于文件和位图");
        data.SetData(DataFormats.UnicodeText, "");
        await PasteClipboardDataAsync(view, data, dir);
        await view.Client.SendInputAsync(new byte[] {13}, default);
        await waitFor(() => screenText().Contains("ACK \"C:\\PW01 file.cs\""), "PW01 文件路径没有优先于位图");
        if (Directory.Exists(dir)) throw new IOException("PW01 文本或文件粘贴错误地创建了截图。");

        data.SetData(DataFormats.FileDrop, Array.Empty<string>());
        await PasteClipboardDataAsync(view, data, dir);
        var saved = Directory.GetFiles(dir, "paste-*.png").Single();
        using (var stream = File.OpenRead(saved))
        {
            var frame = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            if (frame.PixelWidth != 1 || frame.PixelHeight != 1 || !view.Status.Text.Contains(saved))
                throw new IOException("PW01 截图编码或路径反馈错误。");
        }
        await view.Client.SendInputAsync(new byte[] {13}, default);
        var ack = "ACK \"" + saved + "\"";
        await waitFor(() => screenText().Contains(ack), "PW01 子进程未收到截图的完整路径");

        RaisePaneFileDrop(view.Card, [@"C:\PW01 drop.cs", @"C:\two.txt"]);
        await view.Client.SendInputAsync(new byte[] {13}, default);
        await waitFor(() => screenText().Contains("ACK \"C:\\PW01 drop.cs\" C:\\two.txt"), "PW01 窗格拖放未转发至对应子进程");
    }

    private async Task CheckEmbeddedAsync(string report)
    {
        if(!Store.Root.Contains("AgentLauncher-tests-"))throw new InvalidOperationException("Embedded checks require an isolated test root.");
        CheckTerminalMouseWheel((name, passed) => { if (!passed) throw new IOException(name); });
        var imeGeometryCases = CheckTerminalImeGeometry();
        var project=Directory.CreateDirectory(Path.Combine(Store.Root,"project")).FullName;
        var node=Commands.FindExe("node.exe")??throw new IOException("Node fixture missing.");
        const string fixture="process.stdin.setEncoding('utf8');for(let i=0;i<90;i++)console.log('history-'+i);console.log('READY');process.stdin.on('data',s=>{console.log('ACK '+s.trim());if(s.includes('quit'))process.exit(0)});setTimeout(()=>process.exit(2),60000)";
        // ChipDeck requires a Node entry script; a bare REPL is rejected by command resolution.
        var fixturePath=Path.Combine(project,"embedded-flow.js");File.WriteAllText(fixturePath,fixture);
        var slot=new Slot{Enabled=true,AgentId="chipdeck",CustomName="本机 Agent",Profiles=new(){["chipdeck"]=new(){Executable=node,Arguments=[fixturePath]}}};
        config=new Configuration{EmbeddedTerminal=true,Draft=new(){Project=project,Slots=[slot]}};
        Store.Save(configPath,config);Render();
        await LaunchAsync();
        var id=embeddedViews.Keys.Single();
        string ScreenText()
        {
            if(embeddedViews[id].Card.Applied is not {} snapshot)return "";
            var text=new StringBuilder();
            foreach(var cell in snapshot.Visible)if(!cell.IsContinuation)text.Append(cell.Codepoint==0?" ":char.ConvertFromUtf32(cell.Codepoint));
            return text.ToString();
        }
        async Task WaitFor(Func<bool> ready,string message)
        {
            for(var i=0;i<100;i++){if(ready())return;await Task.Delay(100);}
            throw new IOException(message+" / "+embeddedViews[id].Status.Text+" / frames="+embeddedViews[id].Card.View.AppliedCount+" / "+ScreenText().Trim());
        }
        await WaitFor(()=>ScreenText().Contains("READY"),"WPF未收到首屏");
        var plan=status!.Entries!.Single(e=>e.Plan.Id==id).Plan;
        RemoveEmbedded(id);
        if(!await TryShowEmbeddedAsync(plan))throw new IOException("不能从记录重新打开");
        await WaitFor(()=>ScreenText().Contains("READY"),"重新打开未恢复首屏");
        var view=embeddedViews[id];
        var originalTab=view.Tab;
        view.Client!.Dispose();await WaitFor(()=>view.Finished,"断开后未提供重连");
        RaisePaneFileDrop(view.Card, [project]);
        if (!view.Status.Text.Contains("断开")) throw new IOException("PW01 已断开窗格错误地报告拖放成功。");
        var offline = await ReadPaneTranscriptAsync(view);
        if (!offline.StartsWith("# 仅导出最后收到的终端画面。", StringComparison.Ordinal) || !offline.Contains("READY"))
            throw new IOException("PW04 断线导出缺失画面或范围说明。");
        var framesBeforeReconnect=view.Card.View.AppliedCount;
        OpenEmbedded(plan);
        // The client is published before setup returns to live mode; a new frame proves that setup has finished.
        await WaitFor(()=>view.Client is not null&&!view.Finished&&view.Card.View.AppliedCount>framesBeforeReconnect&&ScreenText().Contains("READY"),"失效标签未重连");
        if(!ReferenceEquals(originalTab,view.Tab)||embeddedViews.Count!=1)throw new IOException("重连重复创建标签");
        await CheckMixedTerminalNavigationAsync(plan);
        var liveTop = view.Card.TopLine;
        var liveText = view.Card.ViewportText;
        RaiseTerminalWheel(view.Card, 120);
        await WaitFor(() => view.Card.TopLine < liveTop
            && view.Card.ViewportText != liveText && view.Card.ViewportText.Contains("history-"), "ET08 滚轮未从宿主读回历史");
        RaiseTerminalWheel(view.Card, -120);
        await WaitFor(() => !view.Card.IsReadingHistory, "ET08 滚轮向下未回到最新输出");
        await CheckMalformedTerminalRecoveryAsync(plan);

        view.Card.HandleKeyCommand(Key.F, Key.None, Key.None, ModifierKeys.Control);
        var terminalRoot = workbenchPanes.Single(pane => pane.Id == id).Root;
        var searchBox = ReviewFind<TextBox>(terminalRoot).Single();
        var nextMatch = ReviewFind<Button>(terminalRoot).Single(button => AutomationProperties.GetName(button) == "下一处");
        var closeSearch = ReviewFind<Button>(terminalRoot).Single(button => AutomationProperties.GetName(button) == "关闭搜索");
        var searchStatus = ReviewFind<TextBlock>(terminalRoot)
            .Single(label => AutomationProperties.GetAutomationId(label) == "TerminalSearchStatus");
        if (!searchBox.IsVisible || nextMatch.IsEnabled) throw new IOException("ET08 搜索栏未打开或允许空查询");
        var statusBeforeSearch = view.Status.Text;
        searchBox.Text = "absent-from-fixture";
        nextMatch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitFor(() => searchStatus.Text == "未找到匹配输出", "ET08 搜索栏未显示无匹配");
        searchBox.Text = "history-0";
        if (searchStatus.Text == "未找到匹配输出") throw new IOException("ET08 新查询仍显示旧结果");
        var export = ReadPaneTranscriptAsync(view);
        nextMatch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitFor(() => view.Card.IsReadingHistory && view.Card.ViewportText.Contains("history-0")
            && searchStatus.Text.StartsWith("找到第 ", StringComparison.Ordinal), "ET08 历史搜索未返回已滚出的输出或显示命中位置");
        if (view.Status.Text != statusBeforeSearch) throw new IOException("ET08 搜索覆盖了底部终端状态");
        SaveTerminalScreenshot(report + ".search.png");
        closeSearch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (searchBox.IsVisible) throw new IOException("ET08 搜索栏未关闭");
        var transcript = (await export).Split(Environment.NewLine, StringSplitOptions.None);
        var expectedLines = Enumerable.Range(0,90).Select(index=>"history-"+index);
        if (!transcript.Where(line=>line.StartsWith("history-",StringComparison.Ordinal)).SequenceEqual(expectedLines) || !transcript.Contains("READY"))
            throw new IOException("PW04 导出与搜索并发时丢失、重复或打乱了保留历史。");
        view.Card.Select(0,9);if(view.Card.SelectionText!="history-0")throw new IOException("历史选择复制结果错误");
        view.Card.ReturnToLive();
        if(!view.Card.Paste("中文 Agent"))throw new IOException("输入失败");
        await view.Client!.SendInputAsync(new byte[]{13},default);
        await WaitFor(()=>ScreenText().Contains("ACK 中文 Agent"),"子进程未收到输入");
        await CheckPanePasteAsync(view, ScreenText, WaitFor);
        var splitSizes = await CheckEmbeddedSplitResizeAsync(plan, view, WaitFor);
        SaveTerminalScreenshot(report + ".png");
        view.Card.Paste("quit");await view.Client.SendInputAsync(new byte[]{13},default);
        await WaitFor(()=>Store.Read<Receipt>(Store.ReceiptPath(id)) is {Phase:"Finished",ExitCode:0},"子进程未正常结束");
        await WaitFor(()=>view.Card.Applied?.ExitCode==0,"未收到终态画面");
        var exitedPane = workbenchPanes.Single(pane => pane.Id == id);
        SetWorkbenchPaneStatusForChecks(id, WorkbenchPaneStatus.Exited);
        RaisePaneFileDrop(exitedPane.ExitOverlay, [project]);
        if (!view.Status.IsVisible || !view.Status.Text.Contains("进程已结束") || !exitedPane.ExitOverlay.IsVisible)
            throw new IOException("PW01 已退出窗格覆盖层未隔离拖放或未显示不可输入原因。");
        await view.Client.SendResizeAsync(80,20,default);
        await WaitFor(()=>view.Card.Applied is {Columns:80,Rows:20,ExitCode:0},"已结束输出不能调整尺寸");
        await view.Client.SendInputAsync(Encoding.UTF8.GetBytes("ignored"),default);
        view.Card.Find("history-0");await WaitFor(()=>view.Card.IsReadingHistory&&view.Card.ViewportText.Contains("history-0"),"进程结束后不能回看历史");
        var marker=Store.FilePath(Path.Combine("attempts",id.ToString("N"),"embedded.json"));
        RemoveEmbedded(id);
        for(var i=0;i<100&&EmbeddedHostAlive(marker);i++)await Task.Delay(100);
        if(EmbeddedHostAlive(marker))throw new IOException("关闭已结束视图后宿主未退出");
        Store.Save(report,new{Passed=true,Attempt=id,ImeGeometryCases=imeGeometryCases,RestoredScreen=true,ReconnectedExistingTab=true,ManagementNavigation=true,MalformedResizeRecovery=true,WheelRouting=true,HistorySearch=true,SearchFeedback=true,HistoryCopy=true,PagedTranscript=true,OfflineTranscript=true,PostExitHistory=true,PostExitResize=true,HostExitOnDetach=true,SplitSizes=splitSizes,Input="ACK 中文 Agent",Exit=0});
    }

    private async Task<object> CheckEmbeddedSplitResizeAsync(LaunchItem plan, PaneView view, Func<Func<bool>, string, Task> waitFor)
    {
        var client = view.Client;
        var pane = workbenchPanes.Single(candidate => candidate.Id == plan.Id);
        var siblingIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var id in siblingIds) AttachWorkbenchPane(plan with { Id = id, Name = "布局测试窗格" });
        workbenchPanes.Remove(pane);
        workbenchPanes.Insert(1, pane);
        try
        {
            RelayoutWorkbench();
            FocusWorkbenchPane(pane);
            await Dispatcher.InvokeAsync(UpdateLayout, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            bool SizeMatchesCard() => view.Card.Applied is { } frame && view.Card.IsMeasureValid && view.Card.IsArrangeValid
                && frame.Columns == (int)(view.Card.ActualWidth / view.Card.CurrentCellWidth)
                && frame.Rows == (int)(view.Card.ActualHeight / view.Card.CurrentCellHeight)
                && view.Card.ActualWidth < pane.Body.ActualWidth;
            await waitFor(SizeMatchesCard, "ET08 ConPTY 未收到分屏的行列尺寸");
            var split = view.Card.Applied!;
            pane.MaximizeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await waitFor(() => SizeMatchesCard() && view.Card.Applied!.Rows > split.Rows && view.Card.Applied.Columns >= split.Columns,
                "ET08 ConPTY 放大后未增加可见行数");
            var expanded = view.Card.Applied!;
            pane.MaximizeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await waitFor(() => SizeMatchesCard() && view.Card.Applied is { } frame && frame.Rows == split.Rows
                && frame.Columns == split.Columns, "ET08 ConPTY 未恢复分屏的行列尺寸");
            if (!ReferenceEquals(client, view.Client)) throw new IOException("ET08 切换窗格大小时终端连接被替换。");
            return new { split.Columns, split.Rows, ExpandedColumns = expanded.Columns, ExpandedRows = expanded.Rows };
        }
        finally
        {
            foreach (var id in siblingIds) RemoveEmbedded(id);
        }
    }

    private void SaveTerminalScreenshot(string path)
    {
        UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(this);
        var bitmap = new RenderTargetBitmap((int)(ActualWidth * dpi.DpiScaleX), (int)(ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(this);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        png.Save(output);
    }
    private sealed record StageState(string Stage,Guid Attempt,int AgentPid);
    // 生命周期门：验证普通窗口关闭会停止受管进程并等待账本确认后退出。
    private async Task<string> RunEmbeddedStageAsync(string stage,string statePath)
    {
        if(!Store.Root.Contains("AgentLauncher-tests-"))throw new InvalidOperationException("Lifecycle stages require an isolated test root.");
        if(stage=="reopen")return await RunReopenStageAsync(statePath);
        if(stage=="drain-four")return await RunFourPaneDrainAsync(statePath);
        var project=Directory.CreateDirectory(Path.Combine(Store.Root,"project")).FullName;
        var node=Commands.FindExe("node.exe")??throw new IOException("Node fixture missing.");
        var markPath=Path.Combine(Store.Root,"drain-marker.txt").Replace('\\','/');
        var recordPath=Path.Combine(Store.Root,"interrupt-record.txt").Replace('\\','/');
        var fixture=stage switch
        {
            "interrupt"=>"const fs=require('fs');if(process.stdin.setRawMode)process.stdin.setRawMode(true);process.stdin.setEncoding('latin1');console.log('READY');process.stdin.on('data',s=>{fs.appendFileSync('"+recordPath+"',Buffer.from(s,'latin1'));if(s.includes('\\x03'))process.exit(0)});setTimeout(()=>process.exit(9),120000)",
            "drain"=>"const fs=require('fs');console.log('READY');process.stdin.setEncoding('utf8');process.stdin.on('data',s=>{if(s.includes('go')){const line='X'.repeat(127)+'\\n';let left=65536;function step(){while(left>0){if(!process.stdout.write(line)){left--;process.stdout.once('drain',step);return}left--}process.stdout.write('DRAINDONE\\n',()=>fs.writeFileSync('"+markPath+"','done'))}step()}else if(s.includes('quit'))process.exit(0)});setTimeout(()=>process.exit(9),300000)",
            "close-window" or "crash-wait" or "worker-exit"=>"console.log('READY');process.stdin.setEncoding('utf8');process.stdin.on('data',s=>{if(s.includes('quit'))process.exit(0)});setTimeout(()=>process.exit(9),600000)",
            _=>throw new IOException("未知 lifecycle 阶段: "+stage)
        };
        var fixturePath=Path.Combine(project,"lifecycle-"+stage+".js");File.WriteAllText(fixturePath,fixture);
        var slot=new Slot{Enabled=true,AgentId="chipdeck",CustomName="本机 Agent",Profiles=new(){["chipdeck"]=new(){Executable=node,Arguments=[fixturePath]}}};
        config=new Configuration{EmbeddedTerminal=true,Draft=new(){Project=project,Slots=[slot]}};
        Store.Save(configPath,config);Render();
        await LaunchAsync();
        var id=embeddedViews.Keys.Single();
        string ScreenText()
        {
            if(!embeddedViews.TryGetValue(id,out var view)||view.Card.Applied is not {} snapshot)return "";
            var text=new StringBuilder();
            foreach(var cell in snapshot.Visible)if(!cell.IsContinuation)text.Append(cell.Codepoint==0?" ":char.ConvertFromUtf32(cell.Codepoint));
            return text.ToString();
        }
        async Task WaitFor(Func<bool> ready,string message)
        {
            for(var i=0;i<300;i++){if(ready())return;await Task.Delay(100);}
            var info=embeddedViews.TryGetValue(id,out var current)?current:null;
            throw new IOException(message+" / "+(info?.Status.Text??"视图已分离")+" / frames="+(info is null?-1:info.Card.View.AppliedCount)+" / "+ScreenText().Trim());
        }
        await WaitFor(()=>ScreenText().Contains("READY"),stage+" 未收到首屏");
        var receipt=Store.Read<Receipt>(Store.ReceiptPath(id))??throw new IOException(stage+" 缺少回执");
        if(receipt.Phase!="Started")throw new IOException(stage+" 回执不是 Started: "+receipt.Phase);
        Store.Save(statePath,new{Stage=stage,Attempt=id,AgentPid=receipt.Pid,StartedAt=DateTimeOffset.UtcNow});
        switch(stage)
        {
            case "interrupt":
            {
                await embeddedViews[id].Client!.SendInputAsync(TerminalInput.Interrupt(),default);
                await WaitFor(()=>Store.Read<Receipt>(Store.ReceiptPath(id)) is {Phase:"Finished",ExitCode:0},"中断后子进程未以 0 自然退出");
                var record=File.Exists(recordPath)?File.ReadAllText(recordPath):"";
                if(!record.Contains('\x3'))throw new IOException("0x03 未进入子进程 stdin 记录（"+record.Length+" 字节）");
                RemoveEmbedded(id);
                Store.Save(statePath,new{Stage=stage,Attempt=id,AgentPid=receipt.Pid,Passed=true,InterruptByteReceived=true,RecordBytes=record.Length,Receipt="Finished",ExitCode=0});
                return "exit";
            }
            case "drain":
            {
                var before=embeddedViews[id].Card.Applied?.Generation??0;
                await embeddedViews[id].Client!.SendInputAsync(Encoding.UTF8.GetBytes("go\r"),default);
                await Task.Delay(300);
                var detachedAt=DateTimeOffset.UtcNow;
                RemoveEmbedded(id);
                await WaitFor(()=>File.Exists(markPath),"8 MiB 未在期限内写完");
                var writeMs=(long)(DateTimeOffset.UtcNow-detachedAt).TotalMilliseconds;
                if(writeMs>30000)throw new IOException("8 MiB 写入超过 30 秒: "+writeMs);
                if(!await TryShowEmbeddedAsync(status!.Entries!.Single(e=>e.Plan.Id==id).Plan))throw new IOException("丢弃后不能重新连接既有 host");
                await WaitFor(()=>ScreenText().Contains("DRAINDONE"),"重连后未恢复到最新画面");
                var view=embeddedViews[id];
                var after=view.Card.Applied?.Generation??0;
                var frames=view.Card.View.AppliedCount;
                if(after<=before)throw new IOException($"重连未应用新的完整代: {before} -> {after}");
                if(frames>10)throw new IOException("重连后帧数异常: "+frames);
                view.Card.Paste("quit");await view.Client!.SendInputAsync(new byte[]{13},default);
                await WaitFor(()=>Store.Read<Receipt>(Store.ReceiptPath(id)) is {Phase:"Finished",ExitCode:0},"drain 后子进程未正常结束");
                RemoveEmbedded(id);
                Store.Save(statePath,new{Stage=stage,Attempt=id,AgentPid=receipt.Pid,Passed=true,WriteMs=writeMs,GenerationBefore=before,GenerationAfter=after,FramesAppliedAfterReconnect=frames,Receipt="Finished",ExitCode=0});
                return "exit";
            }
            case "close-window":
            {
                var closed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Exception? closeError=null;
                Closed+=(_,_)=>
                {
                    try
                    {
                        var stoppedReceipt=Store.Read<Receipt>(Store.ReceiptPath(id));
                        var ledger=Store.Read<Ledger>(Store.FilePath("control.json"))??throw new IOException("窗口关闭后账本缺失");
                        var stoppedEntry=ledger.Entries.SingleOrDefault(entry=>entry.Plan.Id==id);
                        var agentAlive=false;
                        try
                        {
                            using var agent=System.Diagnostics.Process.GetProcessById(receipt.Pid);
                            agentAlive=!agent.HasExited&&agent.StartTime.ToUniversalTime().ToFileTimeUtc()==receipt.ProcessTime;
                        }
                        catch(ArgumentException){}
                        catch(InvalidOperationException){}
                        if(!closing||stoppedReceipt?.Phase!="Finished"||stoppedEntry is null||!Store.IsTerminal(stoppedEntry)||agentAlive)
                            throw new IOException("关闭窗口后未完成受管 Agent 停止并确认退出。");
                        // OnLastWindowClose shuts down the Dispatcher as soon as OnClosed returns; persist synchronously first.
                        Store.Save(statePath,new{Stage=stage,Attempt=id,AgentPid=receipt.Pid,WindowCloseStoppedTask=true,State=stoppedEntry.State,Phase=stoppedReceipt.Phase,ExitCode=stoppedReceipt.ExitCode,SameAgentAlive=agentAlive,StartedAt=DateTimeOffset.UtcNow});
                    }
                    catch(Exception ex)when(ex is not OutOfMemoryException)
                    {
                        closeError=ex;
                        Store.Save(statePath+".error.json",new{Stage=stage,Error=ex.ToString()});
                        Environment.ExitCode=1;
                    }
                    finally{closed.TrySetResult();}
                };
                Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                if(closeError is not null)throw closeError;
                return "close-window";
            }
            default: // crash-wait / worker-exit：保持 UI 运行，由外部脚本完成打击动作。
                return "keep-alive";
        }
    }
    private async Task<string> RunReopenStageAsync(string statePath)
    {
        var previous=Store.Read<StageState>(statePath)??throw new IOException("缺少 prepare 阶段状态文件");
        LaunchItem? plan=null;
        for(var i=0;i<200;i++)
        {
            await RefreshAsync();
            plan=status?.Entries?.FirstOrDefault(e=>e.Plan.Id==previous.Attempt&&!Store.IsTerminal(e))?.Plan;
            if(plan!=null)break;
            await Task.Delay(100);
        }
        if(plan is null)throw new IOException("重新打开后账本中没有该尝试的非终态条目");
        var receipt=Store.Read<Receipt>(Store.ReceiptPath(previous.Attempt));
        if(receipt?.Pid!=previous.AgentPid)throw new IOException("回执缺失或 Agent pid 已变化: "+receipt?.Pid);
        if(!await TryShowEmbeddedAsync(plan))throw new IOException("未能从既有 host 恢复终端画面");
        var id=previous.Attempt;
        string ScreenText()
        {
            if(embeddedViews[id].Card.Applied is not {} snapshot)return "";
            var text=new StringBuilder();
            foreach(var cell in snapshot.Visible)if(!cell.IsContinuation)text.Append(cell.Codepoint==0?" ":char.ConvertFromUtf32(cell.Codepoint));
            return text.ToString();
        }
        var restored=false;
        for(var i=0;i<300;i++){restored=ScreenText().Contains("READY");if(restored)break;await Task.Delay(100);}
        if(!restored)throw new IOException("恢复后画面没有 READY / "+embeddedViews[id].Status.Text);
        var view=embeddedViews[id];
        view.Card.Paste("quit");await view.Client!.SendInputAsync(new byte[]{13},default);
        for(var i=0;i<300;i++){if(Store.Read<Receipt>(Store.ReceiptPath(id)) is {Phase:"Finished",ExitCode:0})break;await Task.Delay(100);}
        if(Store.Read<Receipt>(Store.ReceiptPath(id)) is not {Phase:"Finished",ExitCode:0})throw new IOException("恢复后的会话未正常结束");
        RemoveEmbedded(id);
        Store.Save(statePath,new{Stage="reopen",Attempt=id,AgentPid=previous.AgentPid,Passed=true,LedgerShown=true,RestoredScreen=true,SameAgent=true,Receipt="Finished",ExitCode=0});
        return "exit";
    }
}
#endif
