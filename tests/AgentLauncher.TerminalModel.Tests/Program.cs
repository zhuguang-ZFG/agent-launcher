using System.Text;
using AgentLauncher.Core;

// 阶段 1 的模型检查。每个 ET 编号来自 acceptance-checklist.md；本程序不打开 ConPTY，
// 也不证明 SSH、DRAIN、关窗口或 OMP 的任何一项。
var failures = 0;
var executed = 0;

void Check(string id, string what, Func<(bool Ok, string Detail)> test)
{
    executed++;
    try
    {
        var (ok, detail) = test();
        if (ok) Console.WriteLine($"PASS {id} {what} {detail}");
        else { failures++; Console.WriteLine($"FAIL {id} {what} {detail}"); }
    }
    catch (Exception error)
    {
        failures++;
        Console.WriteLine($"FAIL {id} {what} {error.GetType().Name}: {error.Message}");
    }
}

Check("ET01", "宽度和 中文Ag 占 6 列", () =>
{
    var screen = new TerminalScreen();
    screen.Feed("中文Ag");
    var ok = screen.CurrentLineCells == 6
        && screen.CellAt(0, 0) == new TerminalCell('中', 2, 7, 0, false)
        && screen.CellAt(1, 0).IsContinuation
        && screen.CellAt(2, 0) == new TerminalCell('文', 2, 7, 0, false)
        && screen.CellAt(4, 0) == new TerminalCell('A', 1, 7, 0, false)
        && screen.CellAt(5, 0) == new TerminalCell('g', 1, 7, 0, false);
    return (ok, $"cells={screen.CurrentLineCells} 中Width={screen.CellAt(0, 0).Width} 文Width={screen.CellAt(2, 0).Width}");
});

Check("ET02", "SGR 颜色和加粗进格子", () =>
{
    var screen = new TerminalScreen();
    screen.Feed("\u001b[1;31mX");
    var cell = screen.CellAt(0, 0);
    var snapshot = screen.Snapshot();
    snapshot.Primary[0] = TerminalCell.Empty;  // 快照数组是副本，改它不能改屏幕
    var copy = screen.CellAt(0, 0);
    return (cell is { Bold: true, Foreground: 1, Codepoint: 'X' } && copy.Codepoint == 'X', $"Bold={cell.Bold} Foreground={cell.Foreground} copy={copy.Codepoint}");
});

Check("ET03", "UTF-8 跨调用拼成一个汉字", () =>
{
    var screen = new TerminalScreen();
    var bytes = Encoding.UTF8.GetBytes("中");
    screen.Feed(bytes[..1]);
    var first = screen.CurrentLineCells;
    screen.Feed(bytes[1..2]);
    var second = screen.CurrentLineCells;
    screen.Feed(bytes[2..]);
    var cell = screen.CellAt(0, 0);
    return (first == 0 && second == 0 && cell.Codepoint == '中' && cell.Width == 2 && screen.CurrentLineCells == 2,
        $"half={first}/{second} codepoint=U+{cell.Codepoint:X4} width={cell.Width} cells={screen.CurrentLineCells}");
});

Check("ET04", "无换行也不超过列宽", () =>
{
    var screen = new TerminalScreen(20, 4);
    screen.Feed(new string('a', 40));
    var snapshot = screen.Snapshot();
    var widest = 0;
    for (var row = 0; row < 4; row++)
    {
        var last = -1;
        for (var column = 0; column < 20; column++) if (snapshot.Primary[row * 20 + column].Codepoint != 0) last = column;
        widest = Math.Max(widest, last + 1);
    }
    return (screen.CurrentLineCells == 20 && widest == 20 && snapshot.Primary.Length == 80,
        $"CurrentLineCells={screen.CurrentLineCells} widest={widest} visibleArray={snapshot.Primary.Length}");
});

Check("ET05", "CSI 光标和擦除", () =>
{
    var screen = new TerminalScreen();
    screen.Feed("ABCD");
    screen.Feed("\u001b[3G");
    screen.Feed("\u001b[K");
    var ok = screen.CellAt(0, 0).Codepoint == 'A' && screen.CellAt(1, 0).Codepoint == 'B'
        && screen.CellAt(2, 0) == TerminalCell.Empty && screen.CellAt(3, 0) == TerminalCell.Empty
        && screen.CurrentLineCells == 2;
    return (ok, $"cells={screen.CurrentLineCells} [2]={screen.CellAt(2, 0).Codepoint} [3]={screen.CellAt(3, 0).Codepoint}");
});

Check("ET06", "备用屏幕 1049 来回", () =>
{
    var screen = new TerminalScreen();
    screen.Feed("主屏");
    screen.Feed("\u001b[?1049h");
    screen.Feed("备用");
    var inAlternate = screen.Active == ScreenId.Alternate && screen.VisibleText().TrimEnd() == "备用";
    screen.Feed("\u001b[?1049l");
    var ok = inAlternate && screen.Active == ScreenId.Primary && screen.VisibleText().TrimEnd() == "主屏";
    return (ok, $"alternate={inAlternate} primary={screen.VisibleText().TrimEnd()} active={screen.Active}");
});

Check("ET07", "OSC 52 不执行；超长 CSI 丢到终止字节", () =>
{
    var osc = new TerminalScreen();
    osc.Feed("可见");
    osc.Feed("\u001b]52;c;SGVsbG8=\u0007");
    osc.Feed("后");
    var oscText = osc.VisibleText().TrimEnd();
    var oscOk = oscText == "可见后" && !oscText.Contains("SGVsbG8", StringComparison.Ordinal);

    var csi = new TerminalScreen();
    csi.Feed("可见");
    csi.Feed("\u001b[" + new string('1', 5000) + "m");
    csi.Feed("后");
    var csiText = csi.VisibleText().TrimEnd();
    var csiOk = csiText == "可见后";
    return (oscOk && csiOk, $"osc=\"{oscText}\" csi=\"{csiText}\"");
});

Check("ET08", "2000 逻辑行和 8 MiB 消费", () =>
{
    var screen = new TerminalScreen(20, 4);
    var line = Encoding.UTF8.GetBytes(new string('x', 78) + "\r\n");
    var chunk = new byte[line.Length * 512];
    for (var index = 0; index < 512; index++) line.CopyTo(chunk, index * line.Length);
    var total = 8L * 1024 * 1024;
    var fed = 0L;
    while (fed < total) { screen.Feed(chunk); fed += chunk.Length; }
    var snapshot = screen.Snapshot();
    var ok = snapshot.TruncatedLines > 0 && snapshot.Primary.Length == 80
        && screen.ScrollbackLines <= TerminalScreen.MaxScrollbackLines && screen.ScrollbackBytes <= TerminalScreen.MaxScrollbackBytes;
    return (ok, $"fed={fed} truncated={snapshot.TruncatedLines} visibleArray={snapshot.Primary.Length} historyLines={screen.ScrollbackLines} historyBytes={screen.ScrollbackBytes}");
});

Check("ET09", "未协商且未确认的多行粘贴拒绝", () =>
{
    var line = TerminalInput.Paste("npm install\nrm -rf /");
    var carriage = TerminalInput.Paste("a\rb");
    var single = TerminalInput.Paste("echo 中文");
    var ok = line is null && carriage is null && single is not null
        && TerminalInput.MultilinePasteRejected == "多行粘贴已拒绝，避免一次送入多条命令"
        && Encoding.UTF8.GetString(single) == "echo 中文";
    return (ok, $"lf={(line is null ? "null" : "bytes")} cr={(carriage is null ? "null" : "bytes")} message=\"{TerminalInput.MultilinePasteRejected}\"");
});

Check("ET10", "单行 ESC[31m 整段剥离", () =>
{
    var sanitized = TerminalInput.Paste("A\u001b[31m\tB");
    var text = sanitized is null ? "<null>" : Encoding.UTF8.GetString(sanitized);
    var ok = sanitized is not null && text == "A\tB";
    return (ok, $"result=\"{text.Replace("\t", "\\t")}\"");
});

Check("ET11", "键序列和 0x03", () =>
{
    static string Text(byte[] bytes) => string.Concat(bytes.Select(value => value == 0x1B ? "ESC" : value.ToString("X2") + " "));
    var expectations = new (TerminalKey Key, bool Application, byte[] Bytes)[]
    {
        (TerminalKey.Up, false, [0x1B, (byte)'[', (byte)'A']),
        (TerminalKey.Down, false, [0x1B, (byte)'[', (byte)'B']),
        (TerminalKey.Right, false, [0x1B, (byte)'[', (byte)'C']),
        (TerminalKey.Left, false, [0x1B, (byte)'[', (byte)'D']),
        (TerminalKey.Up, true, [0x1B, (byte)'O', (byte)'A']),
        (TerminalKey.Down, true, [0x1B, (byte)'O', (byte)'B']),
        (TerminalKey.Right, true, [0x1B, (byte)'O', (byte)'C']),
        (TerminalKey.Left, true, [0x1B, (byte)'O', (byte)'D']),
        (TerminalKey.Home, false, [0x1B, (byte)'[', (byte)'H']),
        (TerminalKey.End, false, [0x1B, (byte)'[', (byte)'F']),
        (TerminalKey.Home, true, [0x1B, (byte)'O', (byte)'H']),
        (TerminalKey.End, true, [0x1B, (byte)'O', (byte)'F']),
        (TerminalKey.Delete, false, [0x1B, (byte)'[', (byte)'3', (byte)'~']),
        (TerminalKey.Delete, true, [0x1B, (byte)'[', (byte)'3', (byte)'~']),
        (TerminalKey.Backspace, false, [0x7F]),
        (TerminalKey.Backspace, true, [0x7F]),
        (TerminalKey.Enter, false, [0x0D]),
        (TerminalKey.Tab, false, [0x09])
    };
    var mismatches = expectations.Where(entry => !TerminalInput.Key(entry.Key, entry.Application).SequenceEqual(entry.Bytes)).ToArray();
    var interrupt = TerminalInput.Interrupt();
    var ok = mismatches.Length == 0 && interrupt.Length == 1 && interrupt[0] == 0x03;
    return (ok, $"mismatches={mismatches.Length} ctrlC={Text(interrupt)}");
});

Check("ET12", "旧世代丢弃，新世代整表替换", () =>
{
    TerminalCell[] Cells(byte foreground) =>
    [
        new('A', 1, foreground, 0, false), TerminalCell.Empty,
        TerminalCell.Empty, TerminalCell.Empty
    ];
    var view = new TerminalView();
    var red = new TerminalSnapshot(4, ScreenId.Primary, 2, 2, 0, 0, true, false, 0, Cells(1), Cells(7));
    var stale = new TerminalSnapshot(3, ScreenId.Primary, 2, 2, 0, 0, true, false, 0, Cells(2), Cells(7));
    var next = new TerminalSnapshot(5, ScreenId.Primary, 2, 2, 0, 0, true, false, 0, Cells(4), Cells(7));
    var acceptedRed = view.Apply(red);
    var rejectedStale = view.Apply(stale);
    var redKept = view.Current?.Primary[0].Foreground == 1;
    var acceptedNext = view.Apply(next);
    var replaced = view.Current?.Primary[0].Foreground == 4;
    var ok = acceptedRed && !rejectedStale && redKept && acceptedNext && replaced;
    return (ok, $"red={acceptedRed} stale={(rejectedStale ? "accepted" : "rejected")} redKept={redKept} next={acceptedNext} replaced={replaced}");
});

Check("CODEC", "快照编解码、帧和上限", () =>
{
    var screen = new TerminalScreen(20, 4);
    screen.Feed("中文Ag\u001b[1;31m红");
    var snapshot = screen.Snapshot();
    var payload = TerminalWire.EncodeSnapshot(snapshot);
    var decoded = TerminalWire.Decode(payload);
    var roundTrip = decoded?.Snapshot is { } back && back.Generation == snapshot.Generation && back.Columns == 20
        && back.Primary.SequenceEqual(snapshot.Primary) && back.Alternate.SequenceEqual(snapshot.Alternate);

    var worst = new TerminalCell[TerminalScreen.MaxColumns * TerminalScreen.MaxRows];
    for (var index = 0; index < worst.Length; index++) worst[index] = new TerminalCell(0x4E00 + index % 0x1000, 2, 7, 0, false);
    var worstSnapshot = new TerminalSnapshot(1, ScreenId.Primary, TerminalScreen.MaxColumns, TerminalScreen.MaxRows, 0, 0, true, false, 0, worst, worst);
    var worstPayload = TerminalWire.EncodeSnapshot(worstSnapshot);

    var frame = TerminalWire.Frame(payload);
    using var stream = new MemoryStream(frame);
    var reframed = TerminalWire.ReadFrameAsync(stream, CancellationToken.None).GetAwaiter().GetResult();
    var input = TerminalWire.Decode(TerminalWire.EncodeInput([0x03, 0x41]));
    var ok = roundTrip && worstPayload.Length <= TerminalWire.MaxPayload && reframed is not null && reframed.AsSpan().SequenceEqual(payload)
        && input?.Input is { Length: 2 } bytes && bytes[0] == 0x03;
    return (ok, $"roundTrip={roundTrip} worstCase={worstPayload.Length}/{TerminalWire.MaxPayload} frame={frame.Length} input={input?.Input?.Length}");
});

Check("ET12", "拒绝非数字尺寸而不抛出异常", () =>
{
    var rejected=0;
    foreach(var invalid in new[]{"\"80\"","{}","[]","null","true","1.5","2147483648"})
    {
        foreach(var field in new[]{"Columns","Rows"})
        {
            var columns=field=="Columns"?invalid:"80";
            var rows=field=="Rows"?invalid:"24";
            var payload=Encoding.UTF8.GetBytes($"{{\"Kind\":\"resize\",\"Columns\":{columns},\"Rows\":{rows}}}");
            if(TerminalWire.Decode(payload) is null)rejected++;
        }
    }
    var valid=TerminalWire.Decode(TerminalWire.EncodeResize(80,24));
    return (rejected==14&&valid is {Kind:TerminalWire.ResizeKind,Columns:80,Rows:24},$"rejected={rejected}/14 valid={valid?.Columns}x{valid?.Rows}");
});

Check("ET01", "中文横纵缩放保留完整宽字符并清除截断半格", () =>
{
    var screen = new TerminalScreen(20, 4);screen.Feed("中文Ag");
    screen.Resize(40, 4);var wider=screen.VisibleText().TrimEnd()=="中文Ag"&&screen.CellAt(1,0).IsContinuation;
    screen.Resize(40, 8);var taller=screen.VisibleText().TrimEnd()=="中文Ag"&&screen.CellAt(3,0).IsContinuation;
    screen.Resize(3,8);var clipped=screen.VisibleText().TrimEnd()=="中"&&screen.CellAt(2,0)==TerminalCell.Empty;
    return(wider&&taller&&clipped,$"wider={wider} taller={taller} clipped={clipped}");
});

Check("ET09", "bracketed paste 协商、取消和确认多行粘贴", () =>
{
    const string text="中文\r\nnext\rthird\n\u001b[201~\u001b]52;c;secret\u0007\u009b31mDONE\u0003";
    var screen=new TerminalScreen();screen.Feed("\u001b[?2004h");var enabled=screen.Snapshot().BracketedPaste;
    var wrapped=Encoding.UTF8.GetString(TerminalInput.Paste(text,enabled)!);
    screen.Feed("\u001b[?2004l");var disabled=!screen.Snapshot().BracketedPaste;
    var denied=TerminalInput.Paste(text) is null&&TerminalInput.RequiresPasteConfirmation(text,false);
    var confirmed=Encoding.UTF8.GetString(TerminalInput.Paste(text,false,true)!);
    var ok=enabled&&disabled&&denied&&wrapped=="\u001b[200~中文\nnext\nthird\nDONE\u001b[201~"&&confirmed=="中文\rnext\rthird\rDONE";
    return(ok,$"enabled={enabled} disabled={disabled} denied={denied} wrapped={wrapped.Replace("\u001b","ESC")} confirmedBytes={confirmed.Length}");
});

Check("ET11", "Shift+Tab、Ctrl+方向键和标签导航不降级", () =>
{
    var shifted=Encoding.ASCII.GetString(TerminalInput.Key(TerminalKey.Tab,false,TerminalModifiers.Shift));
    var word=Encoding.ASCII.GetString(TerminalInput.Key(TerminalKey.Left,true,TerminalModifiers.Control));
    var combined=Encoding.ASCII.GetString(TerminalInput.Key(TerminalKey.Right,false,TerminalModifiers.Control|TerminalModifiers.Shift));
    var tabs=TerminalInput.Key(TerminalKey.Tab,false,TerminalModifiers.Control).Length;
    return(shifted=="\u001b[Z"&&word=="\u001b[1;5D"&&combined=="\u001b[1;6C"&&tabs==0,$"shiftTab={shifted.Length} ctrlLeft={word.Length} ctrlTabBytes={tabs}");
});

Check("ET08", "历史按需一屏读取、搜索与快照大小无关", () =>
{
    var screen=new TerminalScreen(20,4);
    for(var i=0;i<2050;i++)screen.Feed($"line-{i:D4}\r\n");
    var snapshot=screen.Snapshot();
    var page=screen.Readback(new(1,0));
    var historyText=TerminalText.ExtractLine(page.Cells.AsSpan(0,20));
    var match=screen.Readback(new(2,page.FirstLine,"LINE-2000"));
    var missing=screen.Readback(new(3,page.FirstLine,"absent"));
    var wire=TerminalWire.Decode(TerminalWire.EncodeReadback(match));
    var request=TerminalWire.Decode(TerminalWire.EncodeRead(new(7,page.FirstLine,"line-2000",true)));
    var ok=page.IsWellFormed&&page.Cells.Length==80&&page.FirstLine==47&&historyText=="line-0047"&&snapshot.HistoryLines==2000&&
        match.MatchLine==2000&&match.MatchColumn==0&&missing.MatchLine==-1&&wire?.Readback?.Cells.SequenceEqual(match.Cells)==true&&request?.Request?.Backward==true&&
        TerminalWire.EncodeSnapshot(snapshot).Length<2048&&TerminalWire.Decode(TerminalWire.EncodeRead(new(9,0,new string('x',257)))) is null;
    screen.Feed("\u001b[?1049hALT");var alternate=screen.Readback(new(4,0,"line-2000"));
    ok&=alternate.HistoryLines==0&&alternate.MatchLine==-1&&TerminalText.ExtractLine(alternate.Cells.AsSpan(0,20))=="ALT";
    return(ok,$"first={page.FirstLine} history={snapshot.HistoryLines} pageCells={page.Cells.Length} matchLine={match.MatchLine} alternateHistory={alternate.HistoryLines}");
});

Check("ET01", "选择中文半格和多行空白可准确复制", () =>
{
    var screen=new TerminalScreen(20,4);screen.Feed("中文Ag\r\n\r\n尾行");
    var snapshot=screen.Snapshot();
    var half=TerminalText.Selection(snapshot.Visible,20,1,3);
    var all=TerminalText.Selection(snapshot.Visible,20,0,44);
    var reversed=TerminalText.Selection(snapshot.Visible,20,44,0);
    return(half=="中文"&&all=="中文Ag"+Environment.NewLine+Environment.NewLine+"尾行"&&reversed==all,$"half={half} allLength={all.Length} reversed={reversed==all}");
});

Check("ET08", "同一行多处中文搜索双向循环", () =>
{
    var screen=new TerminalScreen(20,4);screen.Feed("中文 xx 中文\r\nnext");
    var first=screen.Readback(new(1,0,"中文"));
    var second=screen.Readback(new(2,first.MatchLine,"中文",false,first.MatchColumn));
    var wrapped=screen.Readback(new(3,second.MatchLine,"中文",false,second.MatchColumn));
    var previous=screen.Readback(new(4,second.MatchLine,"中文",true,second.MatchColumn));
    return(first.MatchColumn==0&&second.MatchColumn==8&&wrapped.MatchColumn==0&&previous.MatchColumn==0&&first.MatchLength==4,
        $"columns={first.MatchColumn}/{second.MatchColumn}/{wrapped.MatchColumn}/{previous.MatchColumn} width={first.MatchLength}");
});

Check("ET12", "拒绝畸形历史匹配与字符，窄窗搜索不返回隐藏列", () =>
{
    var screen=new TerminalScreen(20,4);screen.Feed("中文 xx 中文\r\nline2\r\nline3\r\nline4\r\n");
    var page=screen.Readback(new(1,0,"中文"));
    var bad= new[]{page with{MatchLength=-1},page with{MatchColumn=20},page with{MatchLine=page.TopLine+page.Rows},page with{Active=(ScreenId)99}};
    var cells=(TerminalCell[])page.Cells.Clone();cells[0]=cells[0] with{Codepoint=0xd800};
    var rejected=bad.All(value=>!value.IsWellFormed&&TerminalWire.Decode(TerminalWire.EncodeReadback(value)) is null)&&!(page with{Cells=cells}).IsWellFormed;
    screen.Resize(3,4);var narrow=screen.Readback(new(2,0,"中文"));var visible=screen.Readback(new(3,0,"中"));
    return(rejected&&narrow.IsWellFormed&&narrow.MatchLine==-1&&visible.IsWellFormed&&visible.MatchLength==2,$"rejected={rejected} narrowMatch={narrow.MatchLine} visibleWidth={visible.MatchLength}");
});

Check("ET19", "256色、24-bit真彩色（分号与冒号）及下划线反显暗淡与光标显隐", () =>
{
    var screen = new TerminalScreen(20, 4);
    screen.Feed("\u001b[2;4;7;38;5;208;48;2;12;34;56mA\u001b[22;24;27;38:2::90:120:150;49mB\u001b[?25l");
    var a = screen.CellAt(0, 0);
    var b = screen.CellAt(1, 0);
    var snap = screen.Snapshot();
    var ok = a.ForegroundColor == TerminalColor.FromIndex256(208)
        && a.BackgroundColor == TerminalColor.FromRgb(12, 34, 56)
        && a.HasStyle(TerminalStyle.Dim) && a.HasStyle(TerminalStyle.Underline) && a.HasStyle(TerminalStyle.Inverse)
        && b.ForegroundColor == TerminalColor.FromRgb(90, 120, 150)
        && b.BackgroundColor == 0 && b.Background == 0
        && !b.HasStyle(TerminalStyle.Dim) && !b.HasStyle(TerminalStyle.Underline) && !b.HasStyle(TerminalStyle.Inverse)
        && !snap.CursorVisible;
    screen.Feed("\u001b[?25h");
    ok &= screen.Snapshot().CursorVisible;
    return (ok, $"aFg=0x{a.ForegroundColor:X8} aBg=0x{a.BackgroundColor:X8} aStyle={a.Style} bFg=0x{b.ForegroundColor:X8}");
});

Check("ET20", "真彩色快照与回读变长编解码往返及最坏情况帧上限", () =>
{
    var screen = new TerminalScreen(20, 4);
    for (var i = 0; i < 6; i++) screen.Feed($"\u001b[4;38;2;{i * 30};100;200;48;5;{16 + i}m行{i}\r\n");
    var snap = screen.Snapshot();
    var decodedSnap = TerminalWire.Decode(TerminalWire.EncodeSnapshot(snap))?.Snapshot;
    var readback = screen.Readback(new(1, 0));
    var decodedReadback = TerminalWire.Decode(TerminalWire.EncodeReadback(readback))?.Readback;

    var worst = new TerminalCell[TerminalScreen.MaxColumns * TerminalScreen.MaxRows];
    for (var i = 0; i < worst.Length; i++)
        worst[i] = new TerminalCell(0x4E00 + i % 0x1000, 1, 7, 0, (i & 1) == 0,
            TerminalColor.FromRgb((byte)(i & 0xFF), (byte)((i >> 4) & 0xFF), (byte)((i >> 8) & 0xFF)),
            TerminalColor.FromRgb((byte)((i * 3) & 0xFF), 40, 80),
            TerminalStyle.Underline);
    var worstSnap = new TerminalSnapshot(1, ScreenId.Primary, TerminalScreen.MaxColumns, TerminalScreen.MaxRows, 0, 0, true, false, 0, worst, worst);
    var worstBytes = TerminalWire.EncodeSnapshot(worstSnap);
    var worstBack = TerminalWire.Decode(worstBytes)?.Snapshot;
    var ok = decodedSnap is not null && decodedSnap.Primary.SequenceEqual(snap.Primary)
        && decodedReadback is not null && decodedReadback.Cells.SequenceEqual(readback.Cells)
        && worstBytes.Length <= TerminalWire.MaxPayload && worstBack is not null && worstBack.Primary.SequenceEqual(worst);
    return (ok, $"worstBytes={worstBytes.Length}/{TerminalWire.MaxPayload}");
});

Check("ET21", "DEC 鼠标私有模式 1000/1002/1003/1006 切换", () =>
{
    var screen = new TerminalScreen(20, 4);
    screen.Feed("\u001b[?1000h\u001b[?1006h");
    var s1 = screen.Snapshot();
    screen.Feed("\u001b[?1002h");
    var s2 = screen.Snapshot();
    screen.Feed("\u001b[?1002l\u001b[?1000l\u001b[?1006l");
    var s3 = screen.Snapshot();
    var ok = s1.MouseMode == 1000 && s1.SgrMouse && s2.MouseMode == 1002 && s2.SgrMouse && s3.MouseMode == 0 && !s3.SgrMouse;
    return (ok, $"m1={s1.MouseMode}/{s1.SgrMouse} m2={s2.MouseMode} m3={s3.MouseMode}/{s3.SgrMouse}");
});

Check("ET22", "双击选词（路径/标识符/中文宽字符）与三击选行", () =>
{
    var screen = new TerminalScreen(40, 3);
    screen.Feed("cd D:\\Users\\pj\\app_1 && 中文测试\r\n第二行内容");
    var cells = screen.Snapshot().Visible;
    var (w1Start, w1End) = TerminalText.WordRange(cells, 40, 6);
    var word1 = TerminalText.Selection(cells, 40, w1Start, w1End);
    var (w2Start, w2End) = TerminalText.WordRange(cells, 40, 25); // 命中汉字右半格或左半格
    var word2 = TerminalText.Selection(cells, 40, w2Start, w2End);
    var (lStart, lEnd) = TerminalText.LineRange(cells, 40, 42);
    var line2 = TerminalText.Selection(cells, 40, lStart, lEnd);
    var ok = word1 == "D:\\Users\\pj\\app_1" && word2 == "中文测试" && line2 == "第二行内容";
    return (ok, $"w1={word1} w2={word2} line2={line2}");
});

Check("ET23", "终端跨行 URL 识别、配对括号保留、句末标点剥离与协议白名单", () =>
{
    var screen = new TerminalScreen(24, 4);
    screen.Feed("见 https://example.com/a(1)_b?x=1&y=2.");
    var cells = screen.Snapshot().Visible;
    var hit1 = TerminalText.FindUrlAt(cells, 24, 6);
    var hit2 = TerminalText.FindUrlAt(cells, 24, 26); // 折行到第 2 行的部分
    var miss = TerminalText.FindUrlAt(cells, 24, 0);
    var safe = TerminalText.IsSafeExternalUrl("https://github.com/zhuguang-ZFG/agent-launcher")
        && TerminalText.IsSafeExternalUrl("http://127.0.0.1:8080/health")
        && !TerminalText.IsSafeExternalUrl("javascript:alert(1)")
        && !TerminalText.IsSafeExternalUrl("file:///C:/Windows/System32/cmd.exe");
    var expected = "https://example.com/a(1)_b?x=1&y=2";
    var ok = hit1 is { Url: var u1 } && u1 == expected
        && hit2 is { Url: var u2 } && u2 == expected
        && hit1.Value.StartIndex == hit2.Value.StartIndex && hit1.Value.EndIndex == hit2.Value.EndIndex
        && miss is null && safe;
    return (ok, $"u1={hit1?.Url} u2={hit2?.Url} safe={safe}");
});

Check("ET24", "TUI 鼠标 SGR 1006 与传统 X10 序列编码及坐标上限保护", () =>
{
    var press = System.Text.Encoding.ASCII.GetString(TerminalInput.Mouse(TerminalMouseButton.Left, TerminalMouseAction.Press, 12, 5, sgr: true));
    var release = System.Text.Encoding.ASCII.GetString(TerminalInput.Mouse(TerminalMouseButton.Left, TerminalMouseAction.Release, 12, 5, sgr: true));
    var ctrlDrag = System.Text.Encoding.ASCII.GetString(TerminalInput.Mouse(TerminalMouseButton.Left, TerminalMouseAction.Drag, 12, 5, sgr: true, TerminalModifiers.Control));
    var wheelUp = System.Text.Encoding.ASCII.GetString(TerminalInput.Mouse(TerminalMouseButton.WheelUp, TerminalMouseAction.Wheel, 3, 2, sgr: true));
    var x10 = TerminalInput.Mouse(TerminalMouseButton.Left, TerminalMouseAction.Press, 1, 1, sgr: false);
    var x10Overflow = TerminalInput.Mouse(TerminalMouseButton.Left, TerminalMouseAction.Press, 230, 1, sgr: false);
    var ok = press == "\u001b[<0;12;5M"
        && release == "\u001b[<0;12;5m"
        && ctrlDrag == "\u001b[<48;12;5M"
        && wheelUp == "\u001b[<64;3;2M"
        && x10.SequenceEqual(new byte[] { 0x1B, (byte)'[', (byte)'M', 32, 33, 33 })
        && x10Overflow.Length == 0;
    return (ok, $"press={press} release={release} ctrlDrag={ctrlDrag} wheelUp={wheelUp} x10Len={x10.Length}/{x10Overflow.Length}");
});

Check("ET30", "DECSTBM 局部滚动区、IND/NEL/RI 反向索引与主屏历史隔离", () =>
{
    var screen = new TerminalScreen(16, 5);
    screen.Feed("HEADER\r\nline-1\r\nline-2\r\nline-3\r\nFOOTER");
    // 锁定第 2..4 行（1-based: 2;4）为滚动区，顶栏第 1 行与底栏第 5 行固定不动
    screen.Feed("\u001b[2;4r\u001b[4;1H\r\nline-4\u001bEline-5");
    var s1 = screen.Snapshot();
    var linesAfterUp = screen.VisibleText().Split('\n');
    // ESC M (RI) 在滚动区顶行第 2 行向下反滚 1 行，腾出空白后写入 top-ins
    screen.Feed("\u001b[2;1H\u001bMtop-ins");
    var linesAfterRi = screen.VisibleText().Split('\n');
    var ok = s1.HistoryLines == 0
        && linesAfterUp[0].TrimEnd() == "HEADER"
        && linesAfterUp[1].TrimEnd() == "line-3"
        && linesAfterUp[2].TrimEnd() == "line-4"
        && linesAfterUp[3].TrimEnd() == "line-5"
        && linesAfterUp[4].TrimEnd() == "FOOTER"
        && linesAfterRi[0].TrimEnd() == "HEADER"
        && linesAfterRi[1].TrimEnd() == "top-ins"
        && linesAfterRi[2].TrimEnd() == "line-3"
        && linesAfterRi[3].TrimEnd() == "line-4"
        && linesAfterRi[4].TrimEnd() == "FOOTER";
    return (ok, $"hist={s1.HistoryLines} up=[{string.Join("|", linesAfterUp.Select(x => x.TrimEnd()))}] ri=[{string.Join("|", linesAfterRi.Select(x => x.TrimEnd()))}]");
});

Check("ET31", "IL/DL 插删行、SU/SD 整区滚屏与背景色擦除 (BCE)", () =>
{
    var screen = new TerminalScreen(14, 5);
    screen.Feed("TOP\r\nA\r\nB\r\nC\r\nBOT");
    screen.Feed("\u001b[2;4r\u001b[2;1H\u001b[48;2;30;40;50m\u001b[1LINS\u001b[0m");
    var afterIl = screen.VisibleText().Split('\n');
    var bceCell = screen.CellAt(5, 1); // INS 右侧被 IL 新插入填充的空白格应携带显式背景色
    screen.Feed("\u001b[3;1H\u001b[1M"); // 删除第 3 行 ("A")，第 4 行 ("B") 上移
    var afterDl = screen.VisibleText().Split('\n');
    screen.Feed("\u001b[1S"); // 滚动区整体上滚 1 行
    var afterSu = screen.VisibleText().Split('\n');
    screen.Feed("\u001b[1T"); // 滚动区整体下滚 1 行
    var afterSd = screen.VisibleText().Split('\n');
    var ok = afterIl[0].TrimEnd() == "TOP" && afterIl[1].TrimEnd() == "INS" && afterIl[2].TrimEnd() == "A" && afterIl[3].TrimEnd() == "B" && afterIl[4].TrimEnd() == "BOT"
        && bceCell.BackgroundColor == TerminalColor.FromRgb(30, 40, 50)
        && afterDl[1].TrimEnd() == "INS" && afterDl[2].TrimEnd() == "B" && afterDl[3].TrimEnd() == "" && afterDl[4].TrimEnd() == "BOT"
        && afterSu[1].TrimEnd() == "B" && afterSu[4].TrimEnd() == "BOT"
        && afterSd[1].TrimEnd() == "" && afterSd[2].TrimEnd() == "B" && afterSd[4].TrimEnd() == "BOT";
    return (ok, $"il=[{string.Join("|", afterIl.Select(x => x.TrimEnd()))}] dl=[{string.Join("|", afterDl.Select(x => x.TrimEnd()))}] bce={bceCell.BackgroundColor:X8}");
});

Check("ET32", "ICH/DCH/ECH/REP 字符级编辑与中文宽字符边界防裂格保护", () =>
{
    var screen = new TerminalScreen(10, 3);
    // 10 列宽写入 4 个汉字（占 0..7 列）：甲(0,1) 乙(2,3) 丙(4,5) 丁(6,7)
    screen.Feed("甲乙丙丁");
    // 光标移到第 2 列（1-based: 2，即 '甲' 的右半格 continuation），插入 3 个空白格 (ICH)：
    // 左端被切开的 '甲'(0,1) 清为空白（原 col 1 空白右移到 col 4），右端挤到末列 col 9 的半个 '丁' 也自动清为空白！
    screen.Feed("\u001b[1;2H\u001b[3@XYZ");
    var snap1 = screen.Snapshot();
    var text1 = screen.VisibleText().Split('\n')[0].TrimEnd();
    var rightEdgeClean = screen.CellAt(9, 0) == TerminalCell.Empty;
    // 第 2 行测试 DCH 删除踩中宽字符半格，以及 ECH 原地擦除与 REP 重复字符
    screen.Feed("\u001b[2;1H甲乙丙丁\u001b[2;2H\u001b[2P");
    var snap2 = screen.Snapshot();
    var text2 = screen.VisibleText().Split('\n')[1].TrimEnd();
    screen.Feed("\u001b[3;1H-\u001b[4b\u001b[3;2H\u001b[2X");
    var text3 = screen.VisibleText().Split('\n')[2].TrimEnd();
    var ok = snap1.IsWellFormed && rightEdgeClean && text1 == " XYZ 乙丙"
        && snap2.IsWellFormed && text2 == "  丙丁"
        && text3 == "-  --";
    return (ok, $"well={snap1.IsWellFormed}/{snap2.IsWellFormed} edge={rightEdgeClean} t1='{text1}' t2='{text2}' t3='{text3}'");
});

Check("ET33", "DECSC/DECRC 与 CSI s/u 光标样式存取、VPA/CNL/CPL、?7l 禁折行与 CSI 3J 清历史", () =>
{
    var screen = new TerminalScreen(10, 4);
    screen.Feed("h1\r\nh2\r\nh3\r\nh4\r\nh5"); // 产生 1 行历史
    var histBefore = screen.Snapshot().HistoryLines;
    screen.Feed("\u001b[3J"); // 清空回滚历史，保留当前可视屏
    var histAfter = screen.Snapshot().HistoryLines;
    screen.Feed("\u001b[2J\u001b[1;4H\u001b[38;2;10;20;30m\u001b7\u001b[3;1H\u001b[0mTEMP\u001b8Z");
    var zCell = screen.CellAt(3, 0);
    // VPA (CSI 2d 保持当前列第 5 列 -> 0-based col 4, row 1), CNL (CSI 1E 到下一行首), ?7l 禁自动换行写超长行钉在末列
    screen.Feed("\u001b[2dV\u001b[1E\u001b[?7l0123456789XYZ\u001b[?7h");
    var lines = screen.VisibleText().Split('\n');
    var ok = histBefore == 1 && histAfter == 0
        && zCell.Codepoint == 'Z' && zCell.ForegroundColor == TerminalColor.FromRgb(10, 20, 30)
        && screen.CellAt(4, 1).Codepoint == 'V'
        && lines[2] == "012345678Z";
    return (ok, $"hist={histBefore}->{histAfter} z={ (char)zCell.Codepoint }/{zCell.ForegroundColor:X8} v={(char)screen.CellAt(4, 1).Codepoint} l2='{lines[2]}'");
});

Check("ET34", "SGR 3/9 斜体删除线编解码与 >4;2m / >1u / 2 q 私有前缀隔离", () =>
{
    var screen = new TerminalScreen(12, 2);
    // TUI 启动常发 >4;2m (modifyOtherKeys)、>1u (Kitty 键盘) 与 2 q (光标形状)，绝不能污染普通 SGR 或光标位置
    screen.Feed("\u001b[>4;2m\u001b[>1u\u001b[2 qN\u001b[3;9mI\u001b[23;29mP");
    var snap = screen.Snapshot();
    var decoded = TerminalWire.Decode(TerminalWire.EncodeSnapshot(snap))?.Snapshot;
    var nCell = decoded?.Primary[0] ?? default;
    var iCell = decoded?.Primary[1] ?? default;
    var pCell = decoded?.Primary[2] ?? default;
    var ok = decoded is not null
        && nCell.Codepoint == 'N' && nCell.Style == 0
        && iCell.Codepoint == 'I' && iCell.HasStyle(TerminalStyle.Italic) && iCell.HasStyle(TerminalStyle.Strikethrough)
        && pCell.Codepoint == 'P' && pCell.Style == 0;
    return (ok, $"nStyle={nCell.Style} iStyle={iCell.Style} pStyle={pCell.Style}");
});

Check("ET35", "TUI 组合键 Alt+Enter、Alt/Ctrl+Backspace、Insert 与 F1-F12 编码", () =>
{
    var altEnter = TerminalInput.Key(TerminalKey.Enter, false, TerminalModifiers.Alt);
    var altBs = TerminalInput.Key(TerminalKey.Backspace, false, TerminalModifiers.Alt);
    var ctrlBs = TerminalInput.Key(TerminalKey.Backspace, false, TerminalModifiers.Control);
    var ins = System.Text.Encoding.ASCII.GetString(TerminalInput.Key(TerminalKey.Insert, false));
    var f1 = System.Text.Encoding.ASCII.GetString(TerminalInput.Key(TerminalKey.F1, false));
    var shiftF2 = System.Text.Encoding.ASCII.GetString(TerminalInput.Key(TerminalKey.F2, false, TerminalModifiers.Shift));
    var f5 = System.Text.Encoding.ASCII.GetString(TerminalInput.Key(TerminalKey.F5, false));
    var ctrlF12 = System.Text.Encoding.ASCII.GetString(TerminalInput.Key(TerminalKey.F12, false, TerminalModifiers.Control));
    var ok = altEnter.SequenceEqual(new byte[] { 0x1B, 0x0D })
        && altBs.SequenceEqual(new byte[] { 0x1B, 0x7F })
        && ctrlBs.SequenceEqual(new byte[] { 0x08 })
        && ins == "\u001b[2~"
        && f1 == "\u001bOP"
        && shiftF2 == "\u001b[1;2Q"
        && f5 == "\u001b[15~"
        && ctrlF12 == "\u001b[24;5~";
    return (ok, $"f1={f1} sF2={shiftF2} f5={f5} cF12={ctrlF12}");
});

Check("ET37", "拖拽与粘贴文件路径安全引号包裹、多文件分隔且不附带回车", () =>
{
    var formatted = TerminalInput.FormatShellPaths(
    [
        @"D:\Users\pj\simple.png",
        @"D:\My Docs\err (1)&test.png",
        "  \r\n  "
    ]);
    var ok = formatted == "D:\\Users\\pj\\simple.png \"D:\\My Docs\\err (1)&test.png\" "
        && !formatted.Contains('\r') && !formatted.Contains('\n')
        && TerminalInput.FormatShellPaths(["\0 \r", "a\r\n\u001b\u009bb", "  "]) == "ab "
        && TerminalInput.FormatShellPaths(["D:\\My Docs\\", "next"]) == "\"D:\\My Docs\\\\\" next "
        && TerminalInput.FormatShellPaths(["a\\\"b"]) == "\"a\\\\\\\"b\" "
        && TerminalInput.FormatShellPaths(["", "   "]) == ""
        && "\"&|<>()[]{}^=;!'+,`~$".All(ch =>
            TerminalInput.FormatShellPaths(["a" + ch + "b"]) == "\"a" + (ch == '"' ? "\\\"" : ch.ToString()) + "b\" ");
    return (ok, $"formatted='{formatted}'");
});

Check("ET38", "工作台网格空间导航、本地路径行列号识别及完整终端日志构建", () =>
{
    var layout3 = WorkbenchLayout.Layout(1000, 700, 3).Tiles;
    var nav3Ok = WorkbenchLayout.NavigateSpatial(layout3, 0, 1, 0) == 1
        && WorkbenchLayout.NavigateSpatial(layout3, 1, 0, 1) == 2
        && WorkbenchLayout.NavigateSpatial(layout3, 2, -1, 0) == 0
        && WorkbenchLayout.NavigateSpatial(layout3, 1, -1, 0) == 0;
    var layout5 = WorkbenchLayout.Layout(1000, 900, 5).Tiles;
    var nav5Ok = WorkbenchLayout.NavigateSpatial(layout5, 2, 0, 1) == 4
        && WorkbenchLayout.NavigateSpatial(layout5, 4, 0, -1) == 2;

    var screen = new TerminalScreen(48, 4);
    screen.Feed("hist-1\r\nhist-2\r\n报错于 src/Core/App.cs:128:9 请检查\r\n另见 D:\\repo\\test.ts(27,5). 完\r\n尾行");
    string? FakeResolve(string candidate) => candidate switch
    {
        "src/Core/App.cs" => @"D:\repo\src\Core\App.cs",
        @"D:\repo\test.ts" => @"D:\repo\test.ts",
        _ => null
    };
    var visible = screen.Snapshot().Visible;
    // 第 2 行（0-based row 1）："报错于 src/Core/App.cs:128:9 请检查" -> col 10 落在 src/Core/App.cs:128:9 上
    var hitRel = TerminalText.FindLinkAt(visible, 48, 1 * 48 + 10, FakeResolve);
    // 第 3 行（0-based row 2）："另见 D:\repo\test.ts(27,5). 完" -> col 10 落在 D:\repo\test.ts(27,5) 上
    var hitAbs = TerminalText.FindLinkAt(visible, 48, 2 * 48 + 10, FakeResolve);
    var capture = screen.CaptureTranscript();
    var window = capture.ReadPage(new(1, 0, TranscriptId: 1));
    var history = Enumerable.Range(0, window.Rows).Select(i => TerminalText.ExtractLine(window.Cells.AsSpan(i * window.Columns, window.Columns))).ToArray();
    var last = capture.ReadPage(new(2, window.HistoryLines, TranscriptId: 1));
    var transcript = TerminalText.BuildTranscript(history, last.Cells, last.Columns, "# header");
    var ok = nav3Ok && nav5Ok
        && hitRel is { Kind: TerminalLinkKind.LocalPath, Target: @"D:\repo\src\Core\App.cs", Line: 128, Column: 9 }
        && hitAbs is { Kind: TerminalLinkKind.LocalPath, Target: @"D:\repo\test.ts", Line: 27, Column: 5 }
        && transcript.Contains("# header") && transcript.Contains("hist-1") && transcript.Contains("尾行");
    return (ok, $"nav={nav3Ok}/{nav5Ok} rel={hitRel?.Target}:{hitRel?.Line}:{hitRel?.Column} abs={hitAbs?.Target}:{hitAbs?.Line}:{hitAbs?.Column}");
});

Check("PW04", "本地路径保留文件名中的方括号和空格并剥离诊断标点", () =>
{
    var screen = new TerminalScreen(64, 4);
    screen.Feed("(app/[slug]/page.tsx:42), \"work notes.txt\":7:2: message");
    var cells = screen.Snapshot().Visible;
    string? Resolve(string value) => value is "app/[slug]/page.tsx" or "work notes.txt" ? value : null;
    var bracket = TerminalText.FindLinkAt(cells, 64, 7, Resolve);
    var quoted = TerminalText.FindLinkAt(cells, 64, 31, Resolve);
    return (bracket is { Target: "app/[slug]/page.tsx", Line: 42 } && quoted is { Target: "work notes.txt", Line: 7, Column: 2 },
        $"bracket={bracket} quoted={quoted}");
});

Check("PW04", "分页日志保留缩放前的完整历史并隔离导出期间的屏幕变化", () =>
{
    var screen = new TerminalScreen(25, 4);
    for (var i = 0; i < 130; i++) screen.Feed($"line-{i:D3}-long-tail\r\n");
    screen.Resize(8, 4);
    var frozen = screen.CaptureTranscript();
    screen.Feed("\u001b[3J\u001b[?1049hnew");
    var history = new List<string>();
    var pages = 0;
    while (true)
    {
        var page = frozen.ReadPage(new(++pages, history.Count, TranscriptId: 5));
        if (!page.IsWellFormed || page.TranscriptId != 5 || pages > 5) return (false, "invalid export page");
        if (history.Count == page.HistoryLines)
        {
            var log = TerminalText.BuildTranscript(history, page.Cells, page.Columns);
            var alt = screen.CaptureTranscript().ReadPage(new(1, 0, TranscriptId: 6));
            return (pages > 2 && history.SequenceEqual(Enumerable.Range(0, 127).Select(i => $"line-{i:D3}-long-tail"))
                && log.EndsWith("line-129" + Environment.NewLine) && !log.Contains("new")
                && alt.HistoryLines == 0 && alt.Active == ScreenId.Alternate, $"pages={pages} history={history.Count}");
        }
        for (var row = 0; row < page.Rows; row++)
            history.Add(TerminalText.ExtractLine(page.Cells.AsSpan(row * page.Columns, page.Columns)));
    }
});

Check("ET39", "终端配色独立于应用主题并随配置往返保存", () =>
{
    foreach (var theme in new[] { "slate", "light", "classic" })
    {
        var document = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(new Configuration()))!;
        document["TerminalTheme"] = theme;
        document["Theme"] = "dark";
        var restored = System.Text.Json.JsonSerializer.Deserialize<Configuration>(document.ToJsonString())!;
        var saved = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(restored))!;
        if (saved["TerminalTheme"]?.GetValue<string>() != theme || saved["Theme"]?.GetValue<string>() != "dark")
            return (false, $"lost terminal preference: {theme}");
    }
    return (true, "slate/light/classic survive reload independently");
});

Check("ET39", "旧配置缺少终端配色时采用墨蓝灰且不改变任务快照", () =>
{
    var original = new Configuration();
    var document = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(original))!;
    document.AsObject().Remove("TerminalTheme");
    var restored = System.Text.Json.JsonSerializer.Deserialize<Configuration>(document.ToJsonString())!;
    var saved = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(restored))!;
    return (saved["TerminalTheme"]?.GetValue<string>() == "slate"
        && System.Text.Json.JsonSerializer.Serialize(restored.Draft) == System.Text.Json.JsonSerializer.Serialize(original.Draft), "legacy default and frozen draft");
});

Console.WriteLine($"SUMMARY executed={executed} failed={failures}");
return failures == 0 ? 0 : 1;
