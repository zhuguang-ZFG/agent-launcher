using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using AgentLauncher.Core;

namespace AgentLauncher.App;

// 嵌入式终端卡片：只应用版本化的完整快照，不持有 ConPTY、不解析命令、不保存可续接的原始字节流。
// 开关为 false 时这个控件不会出现在窗口里（ET18）。
public sealed class TerminalCard : FrameworkElement
{
    public const double CellWidth = 8;
    public const double CellHeight = 18;
    public const double FontSize = 13;
    public const int MinZoomPercent = 75;
    public const int MaxZoomPercent = 200;

    public int ZoomPercent { get; private set; } = 100;
    public double CurrentFontSize => Math.Round(FontSize * ZoomPercent / 100.0, 2);
    public double CurrentCellWidth => ZoomPercent == 100 ? CellWidth : Math.Max(5.0, Math.Round(CellWidth * ZoomPercent / 100.0, 1));
    public double CurrentCellHeight => ZoomPercent == 100 ? CellHeight : Math.Max(12.0, Math.Round(CellHeight * ZoomPercent / 100.0, 1));

    private static readonly Brush[] DefaultPalette = CreatePalette(TerminalThemes.Slate);
    private Brush[] palette = DefaultPalette;
    private TerminalPalette theme = TerminalThemes.Slate;

    private static readonly FontFamily MonoFamily = new("Cascadia Mono, Consolas, Courier New");
    private static readonly Typeface Regular = new(MonoFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface BoldFace = new(MonoFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Typeface ItalicFace = new(MonoFamily, FontStyles.Italic, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface BoldItalicFace = new(MonoFamily, FontStyles.Italic, FontWeights.Bold, FontStretches.Normal);
    private Brush cursorBrush = FromRgb(TerminalThemes.Slate.Cursor);
    private Brush matchHighlightBrush = FromRgb(TerminalThemes.Slate.Search, 80);
    private Brush selectionHighlightBrush = FromRgb(TerminalThemes.Slate.Selection, 110);
    private Brush hoveredUrlBrush = FromRgb(TerminalThemes.Slate.Link);
    private Brush imeSurfaceBrush = FromRgb(TerminalThemes.Slate.ImeSurface);

    private const int MaximumCachedGlyphs = 2048;
    private const int MaximumCachedBrushes = 512;
    private readonly Dictionary<(int Codepoint, Brush Foreground, bool Bold, bool Italic), DrawingGroup> glyphs = new();
    private readonly Dictionary<uint, Brush> rgbBrushes = new();
    private double glyphPixelsPerDip;
    private string? glyphCulture;

    public TerminalView View { get; } = new();
    public TerminalSnapshot? Applied => View.Current;
    public string? RejectedPaste { get; private set; }
    private TerminalReadback? page;
    private int requestId;
    private int? requestedTop;
    private TerminalReadRequest? pendingRequest;
    private TerminalCell[]? selectedCells;
    private int selectedColumns;
    private int selectedRows;
    private int selectionAnchor;
    private int selectionEnd;
    private bool selecting;
    private int selectionGranularity;
    private (int Start, int End) dragOriginRange;
    private (int Start, int End)? hoveredUrlRange => HoveredLink is { } link ? (link.StartIndex, link.EndIndex) : null;
    private string? imeCompositionText;
    private (IntPtr Handle, Int32Rect Bounds)? lastImePosition;
#if INTEGRATION_TESTS
    internal Int32Rect? ImeBoundsForChecks => lastImePosition?.Bounds;
#endif
    private bool suppressNextContextMenu;
    private bool ptyMouseDragging;
    private TerminalMouseButton ptyMouseButton = TerminalMouseButton.None;
    private bool ptyRightPressed;
    private (int Col, int Row) lastPtyMouseCell;

    public int FirstLine => Applied?.Active == ScreenId.Primary ? Applied.TruncatedLines : 0;
    public int HistoryLines => Applied?.HistoryLines ?? 0;
    public int TopLine => requestedTop ?? page?.TopLine ?? FirstLine + HistoryLines;
    public bool IsReadingHistory => requestedTop is not null || page is not null;
    public bool HasSelection => selectedCells is not null && selectionAnchor != selectionEnd;
    public string SelectionText => selectedCells is null ? "" : TerminalText.Selection(selectedCells, selectedColumns, selectionAnchor, selectionEnd);
    public string ViewportText => TerminalText.Selection(DisplayCells, DisplayColumns, 0, DisplayCells.Length);
    public string? SearchStatus { get; private set; }
    internal string? SearchFeedback(string query)
    {
        if (pendingRequest?.Search is { } pending && pending == query) return "正在搜索…";
        return pendingRequest is null && page?.Search == query ? SearchStatus : null;
    }
    public TerminalLinkHit? HoveredLink { get; private set; }
    public Func<string, string?>? ResolveLocalPath { get; set; }
    private TerminalCell[] DisplayCells => selectedCells ?? page?.Cells ?? Applied?.Visible ?? [];
    private int DisplayColumns => selectedCells is not null ? selectedColumns : page?.Columns ?? Applied?.Columns ?? 80;
    private int DisplayRows => selectedCells is not null ? selectedRows : page?.Rows ?? Applied?.Rows ?? 4;

    // 卡片把输入字节交给宿主转发给 ConPTY；卡片自己不创建进程、不碰 Job。
    public event Action<byte[]>? Input;
    public event Action<TerminalReadRequest>? ReadRequested;
    public event Action? ViewportChanged;
    public event Action? CopyRequested;
    public event Action? PasteRequested;
    public event Action? SearchRequested;
    public event Action<int>? NavigateTab;
    public event Action<TerminalLinkHit>? OpenLinkRequested;
    public event Action? ZoomChanged;
    public event Action? AttentionSignaled;
    public event Action? UserInteracted;
    public event Action<string[]>? FilesDropped;

    public TerminalCard()
    {
        Focusable = true;
        AllowDrop = true;
        ClipToBounds = true;
        Cursor = Cursors.IBeam;
        InputMethod.SetIsInputMethodEnabled(this, true);
        TextCompositionManager.AddPreviewTextInputStartHandler(this, OnPreviewTextInputStart);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(this, OnPreviewTextInputUpdate);
    }

    public static readonly DependencyProperty BackgroundProperty = DependencyProperty.Register(nameof(Background), typeof(Brush), typeof(TerminalCard),
        new FrameworkPropertyMetadata(FromRgb(TerminalThemes.Slate.Background), FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush Background { get => (Brush)GetValue(BackgroundProperty); set => SetValue(BackgroundProperty, value); }
    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(TerminalCard),
        new FrameworkPropertyMetadata(DefaultPalette[7], FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); private set => SetValue(ForegroundProperty, value); }
    public string ThemeId => theme.Id;

    public static Brush BrushFor(byte foreground) => DefaultPalette[foreground & 0xF];

    public static Brush ColorOf(int foreground) => DefaultPalette[foreground & 0xF];

    public void SetTheme(string? id)
    {
        var next = TerminalThemes.Get(id);
        if (ReferenceEquals(theme, next)) return;
        theme = next;
        palette = ReferenceEquals(next, TerminalThemes.Slate) ? DefaultPalette : CreatePalette(next);
        Background = FromRgb(next.Background);
        Foreground = palette[7];
        cursorBrush = FromRgb(next.Cursor);
        matchHighlightBrush = FromRgb(next.Search, 80);
        selectionHighlightBrush = FromRgb(next.Selection, 110);
        hoveredUrlBrush = FromRgb(next.Link);
        imeSurfaceBrush = FromRgb(next.ImeSurface);
        glyphs.Clear(); rgbBrushes.Clear();
        InvalidateVisual();
    }

    private static Brush[] CreatePalette(TerminalPalette theme) => Enumerable.Range(0, 16).Select(index => FromRgb(theme.Ansi(index))).ToArray();
    private static Brush FromRgb(uint color, byte alpha = 255)
    {
        var (r, g, b) = TerminalPalette.Rgb(color);
        return FrozenArgb(alpha, r, g, b);
    }

    public static Key ResolveEffectiveKey(Key key, Key imeProcessedKey, Key systemKey) =>
        key == Key.ImeProcessed && imeProcessedKey != Key.None ? imeProcessedKey :
        key == Key.System && systemKey != Key.None ? systemKey : key;

    // 只接受更新的世代；旧快照不会改动已经画出来的格子。
    public bool Show(TerminalSnapshot snapshot)
    {
        var previous = Applied;
        if (!View.Apply(snapshot)) return false;
        if (previous is not null && previous.Active != snapshot.Active) ReturnToLive();
        else if (previous is not null && (previous.Columns != snapshot.Columns || previous.Rows != snapshot.Rows))
        {
            var restore = IsReadingHistory; var top = TopLine; var search = pendingRequest?.Search ?? page?.Search;
            ReturnToLive(); if (restore) RequestRead(top, search);
        }
        else if (page is not null && page.TopLine < FirstLine) RequestRead(FirstLine);
        if (previous is not null && snapshot.BellCount > previous.BellCount && snapshot.ExitCode is null)
            AttentionSignaled?.Invoke();
        if (IsKeyboardFocused) UpdateImeWindowPosition();
        ViewportChanged?.Invoke();
        InvalidateMeasure();
        InvalidateVisual();
        return true;
    }

    public void SetZoomPercent(int percent)
    {
        var clamped = Math.Clamp(percent, MinZoomPercent, MaxZoomPercent);
        if (clamped == ZoomPercent) return;
        ZoomPercent = clamped;
        glyphs.Clear();
        InvalidateMeasure();
        InvalidateVisual();
        if (IsKeyboardFocused) UpdateImeWindowPosition();
        ViewportChanged?.Invoke();
        ZoomChanged?.Invoke();
    }

    public void AdjustZoom(int deltaPercent) => SetZoomPercent(ZoomPercent + deltaPercent);
    public void ResetZoom() => SetZoomPercent(100);

    public void ClearScreen()
    {
        ReturnToLive();
        ClearSelection();
        UserInteracted?.Invoke();
        Input?.Invoke([0x0C]);
    }

    public bool ShowReadback(TerminalReadback readback)
    {
        if (Applied is not { } snapshot || !readback.IsWellFormed || readback.RequestId != requestId || readback.Active != snapshot.Active ||
            readback.Columns != snapshot.Columns || readback.Rows != snapshot.Rows) return false;
        page = readback; requestedTop = null; pendingRequest = null; ClearSelection(); ClearHoveredUrl();
        SearchStatus = readback.Search is null ? null : readback.MatchLine < 0 ? "未找到匹配输出" : $"找到第 {readback.MatchLine + 1} 行";
        InvalidateVisual(); ViewportChanged?.Invoke(); return true;
    }

    public void ReturnToLive()
    {
        NextViewportId(); requestedTop = null; pendingRequest = null; page = null; SearchStatus = null; ClearSelection(); ClearHoveredUrl(); InvalidateVisual(); ViewportChanged?.Invoke();
    }

    public void ScrollLines(int lines) => ScrollTo(TopLine + lines);

    public void ScrollTo(int top)
    {
        top = Math.Clamp(top, FirstLine, FirstLine + HistoryLines);
        if (top == FirstLine + HistoryLines) ReturnToLive();
        else RequestRead(top);
    }

    public void Find(string query, bool backward = false)
    {
        if (string.IsNullOrWhiteSpace(query)) return;
        var repeat = page?.Search == query && page.MatchLine >= 0;
        RequestRead(repeat ? page!.MatchLine : TopLine, query, backward, repeat ? page!.MatchColumn : -1);
    }

    private int NextViewportId() => requestId = requestId % TerminalReadRequest.MaxViewportId + 1;

    private void RequestRead(int top, string? search = null, bool backward = false, int searchColumn = -1)
    {
        if (Applied is null) return;
        ClearSelection(); ClearHoveredUrl(); requestedTop = Math.Clamp(top, FirstLine, FirstLine + HistoryLines);
        pendingRequest = new TerminalReadRequest(NextViewportId(), Math.Max(0, top), search, backward, searchColumn);
        ReadRequested?.Invoke(pendingRequest); ViewportChanged?.Invoke();
    }

    public void Select(int anchor, int end)
    {
        if (selectedCells is null) { selectedColumns = DisplayColumns; selectedRows = DisplayRows; selectedCells = DisplayCells; }
        selectionAnchor = Math.Clamp(anchor, 0, selectedCells.Length); selectionEnd = Math.Clamp(end, 0, selectedCells.Length); InvalidateVisual();
    }

    public void SelectAll()
    {
        ClearSelection();
        var cells = DisplayCells;
        if (cells.Length == 0) return;
        var limit = cells.Length;
        while (limit > 0 && cells[limit - 1].Codepoint == 0 && !cells[limit - 1].IsContinuation) limit--;
        if (limit > 0) Select(0, limit);
    }

    public void SelectWordAt(Point position)
    {
        ClearSelection();
        var cells = DisplayCells;
        if (cells.Length == 0) return;
        var (start, end) = TerminalText.WordRange(cells, DisplayColumns, CellIndexAt(position));
        Select(start, end);
    }

    public void SelectLineAt(Point position)
    {
        ClearSelection();
        var cells = DisplayCells;
        if (cells.Length == 0) return;
        var (start, end) = TerminalText.LineRange(cells, DisplayColumns, CellIndexAt(position));
        Select(start, end);
    }

    public void ClearSelection() { selectedCells = null; selectionAnchor = selectionEnd = 0; selectionGranularity = 0; InvalidateVisual(); }

    public (Brush Foreground, Brush? Background) ResolveCellBrushesForTest(TerminalCell cell) => ResolveCellBrushes(cell);

    private (Brush Foreground, Brush? Background) ResolveCellBrushes(TerminalCell cell)
    {
        if (!cell.HasExtendedAttributes)
            return (palette[cell.Foreground & 0xF], cell.Background != 0 ? palette[cell.Background & 0xF] : null);

        var explicitBg = cell.BackgroundColor != 0 || cell.Background != 0 || cell.HasStyle(TerminalStyle.ExplicitBackground);
        var (fR, fG, fB) = theme.Resolve(cell.ForegroundColor, cell.Foreground, isBackground: false);
        var (bR, bG, bB) = theme.Resolve(cell.BackgroundColor, cell.Background, isBackground: true, explicitBackground: explicitBg);
        var inverse = cell.HasStyle(TerminalStyle.Inverse);
        if (inverse)
        {
            (fR, fG, fB, bR, bG, bB) = (bR, bG, bB, fR, fG, fB);
            explicitBg = true;
        }
        var dim = cell.HasStyle(TerminalStyle.Dim);
        if (dim)
        {
            fR = (byte)((fR * 3 + bR * 2) / 5);
            fG = (byte)((fG * 3 + bG * 2) / 5);
            fB = (byte)((fB * 3 + bB * 2) / 5);
        }
        var fg = !inverse && !dim && cell.ForegroundColor == 0 ? palette[cell.Foreground & 0xF] : GetRgbBrush(fR, fG, fB);
        var bg = !explicitBg ? null : !inverse && cell.BackgroundColor == 0 ? palette[cell.Background & 0xF] : GetRgbBrush(bR, bG, bB);
        return (fg, bg);
    }

    private Brush GetRgbBrush(byte r, byte g, byte b)
    {
        var key = ((uint)r << 16) | ((uint)g << 8) | b;
        if (rgbBrushes.TryGetValue(key, out var cached)) return cached;
        if (rgbBrushes.Count >= MaximumCachedBrushes) rgbBrushes.Clear();
        var created = Frozen(r, g, b);
        rgbBrushes.Add(key, created);
        return created;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var snapshot = Applied;
        // An older, larger screen must not set the render size of a newly narrowed pane.
        return new Size(
            Math.Min(availableSize.Width, CurrentCellWidth * (snapshot?.Columns ?? 80)),
            Math.Min(availableSize.Height, CurrentCellHeight * (snapshot?.Rows ?? 4)));
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var snapshot = Applied;
        var cw = CurrentCellWidth; var ch = CurrentCellHeight; var fs = CurrentFontSize;
        var width = ActualWidth > 0 ? ActualWidth : cw * 80;
        var height = ActualHeight > 0 ? ActualHeight : ch * 4;
        drawing.DrawRectangle(Background, null, new Rect(0, 0, width, height));
        if (snapshot is null) return;
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var culture = CultureInfo.CurrentUICulture;
        if (glyphPixelsPerDip != pixelsPerDip || glyphCulture != culture.Name)
        {
            glyphs.Clear(); glyphPixelsPerDip = pixelsPerDip; glyphCulture = culture.Name;
        }
        var cells = DisplayCells; var columns = DisplayColumns; var rows = DisplayRows;
        for (var row = 0; row < rows; row++)
        {
            var column = 0;
            while (column < columns)
            {
                var index = row * columns + column;
                if (index >= cells.Length) break;
                var cell = cells[index];
                if (cell.IsContinuation) { column++; continue; }
                // 背景仍按相同视觉属性合并；字形逐格定位，不能用整段文本的自然字宽推进。
                var run = 0;
                while (column + run < columns)
                {
                    var next = cells[index + run];
                    if (next.IsContinuation) { run++; continue; }
                    if (next.Foreground != cell.Foreground || next.Background != cell.Background || next.Bold != cell.Bold
                        || next.ForegroundColor != cell.ForegroundColor || next.BackgroundColor != cell.BackgroundColor || next.Style != cell.Style) break;
                    run++;
                }
                var span = Math.Max(1, run);
                var (fgBrush, bgBrush) = ResolveCellBrushes(cell);
                var origin = new Rect(column * cw, row * ch, span * cw, ch);
                if (bgBrush is not null) drawing.DrawRectangle(bgBrush, null, origin);
                for (var offset = 0; offset < run; offset++)
                {
                    var next = cells[index + offset];
                    if (next.IsContinuation || next.Codepoint is 0 or 32) continue;
                    var italic = next.HasStyle(TerminalStyle.Italic);
                    var key = (next.Codepoint, fgBrush, next.Bold, italic);
                    if (!glyphs.TryGetValue(key, out var glyph))
                    {
                        if (glyphs.Count >= MaximumCachedGlyphs) glyphs.Clear();
                        var typeface = next.Bold ? (italic ? BoldItalicFace : BoldFace) : (italic ? ItalicFace : Regular);
                        var formatted = new FormattedText(char.ConvertFromUtf32(next.Codepoint), culture, FlowDirection.LeftToRight,
                            typeface, fs, fgBrush, pixelsPerDip);
                        glyph = new DrawingGroup();
                        using (var context = glyph.Open()) context.DrawText(formatted, new Point());
                        glyph.Freeze(); glyphs.Add(key, glyph);
                    }
                    drawing.PushTransform(new TranslateTransform((column + offset) * cw, row * ch));
                    drawing.DrawDrawing(glyph);
                    drawing.Pop();
                }
                if (cell.HasStyle(TerminalStyle.Underline))
                    drawing.DrawRectangle(fgBrush, null, new Rect(column * cw, row * ch + ch - 2, span * cw, 1.2));
                if (cell.HasStyle(TerminalStyle.Strikethrough))
                    drawing.DrawRectangle(fgBrush, null, new Rect(column * cw, row * ch + Math.Floor(ch * 0.52), span * cw, 1.1));
                column += span;
            }
        }
        if (hoveredUrlRange is var (urlStart, urlEnd) && urlEnd > urlStart && columns > 0)
        {
            for (var row = urlStart / columns; row <= (urlEnd - 1) / columns && row < rows; row++)
            {
                var left = Math.Max(urlStart, row * columns) - row * columns;
                var right = Math.Min(urlEnd, (row + 1) * columns) - row * columns;
                if (right > left)
                    drawing.DrawRectangle(hoveredUrlBrush, null, new Rect(left * cw, row * ch + ch - 2, (right - left) * cw, 1.4));
            }
        }
        if (page is { MatchLine: >= 0, MatchColumn: >= 0 } match)
        {
            var row = match.MatchLine - match.TopLine;
            if (row >= 0 && row < rows) drawing.DrawRectangle(matchHighlightBrush, null,
                new Rect(match.MatchColumn * cw, row * ch, Math.Min(match.MatchLength, columns - Math.Min(columns, match.MatchColumn)) * cw, ch));
        }
        if (HasSelection)
        {
            var start = Math.Min(selectionAnchor, selectionEnd); var end = Math.Max(selectionAnchor, selectionEnd);
            for (var row = start / columns; row <= (end - 1) / columns; row++)
            {
                var left = Math.Max(start, row * columns) - row * columns; var right = Math.Min(end, (row + 1) * columns) - row * columns;
                drawing.DrawRectangle(selectionHighlightBrush, null, new Rect(left * cw, row * ch, (right - left) * cw, ch));
            }
        }
        if (snapshot.CursorVisible && !IsReadingHistory && selectedCells is null)
        {
            var cursor = new Rect(snapshot.CursorColumn * cw, snapshot.CursorRow * ch, cw, ch);
            if (IsKeyboardFocused) drawing.DrawRectangle(cursorBrush, null, new Rect(cursor.X, cursor.Y + ch - 2, cw, 2));
            else drawing.DrawRectangle(null, new Pen(cursorBrush, 1), cursor);
        }
        if (!string.IsNullOrEmpty(imeCompositionText) && !IsReadingHistory)
        {
            var formatted = new FormattedText(imeCompositionText, culture, FlowDirection.LeftToRight, Regular, fs, palette[7], pixelsPerDip);
            var x = Math.Clamp(snapshot.CursorColumn * cw, 0, Math.Max(0, width - formatted.Width - 4));
            var y = Math.Clamp(snapshot.CursorRow * ch, 0, Math.Max(0, height - ch));
            var boxWidth = Math.Max(cw, formatted.Width + 4);
            drawing.DrawRectangle(imeSurfaceBrush, null, new Rect(x, y, boxWidth, ch));
            drawing.DrawText(formatted, new Point(x + 2, y));
            drawing.DrawRectangle(cursorBrush, null, new Rect(x, y + ch - 2, boxWidth, 1.5));
        }
    }

    public bool HandleKeyCommand(Key rawKey, Key imeProcessedKey, Key systemKey, ModifierKeys modifiers)
    {
        var key = ResolveEffectiveKey(rawKey, imeProcessedKey, systemKey);
        var ctrl = modifiers.HasFlag(ModifierKeys.Control);
        var shift = modifiers.HasFlag(ModifierKeys.Shift);
        var alt = modifiers.HasFlag(ModifierKeys.Alt);

        if (ctrl && !alt)
        {
            if (key == Key.Tab) { NavigateTab?.Invoke(shift ? -1 : 1); return true; }
            if (key is Key.OemPlus or Key.Add) { AdjustZoom(10); return true; }
            if (key is Key.OemMinus or Key.Subtract) { AdjustZoom(-10); return true; }
            if (key is Key.D0 or Key.NumPad0 && !shift) { ResetZoom(); return true; }
            if (key == Key.F && !shift) { SearchRequested?.Invoke(); return true; }
            if (key == Key.V) { PasteRequested?.Invoke(); return true; }
            if (key == Key.Insert && !shift) { CopyRequested?.Invoke(); return true; }
            if (key == Key.C && shift) { CopyRequested?.Invoke(); return true; }
            if (key == Key.C && !shift && HasSelection) { CopyRequested?.Invoke(); ClearSelection(); return true; }
            if (key == Key.A && shift) { SelectAll(); return true; }
            if (shift && key is Key.Up or Key.Down) { ScrollLines(key == Key.Up ? -1 : 1); return true; }
            if (shift && key is Key.Home or Key.End) { if (key == Key.Home) ScrollTo(FirstLine); else ReturnToLive(); return true; }
        }
        if (modifiers == ModifierKeys.Shift && key == Key.Insert) { PasteRequested?.Invoke(); return true; }
        if (modifiers == ModifierKeys.Shift && key is Key.PageUp or Key.PageDown)
        { ScrollLines((key == Key.PageUp ? -1 : 1) * Math.Max(1, DisplayRows - 1)); return true; }
        if (rawKey != Key.ImeProcessed && key == Key.Escape && (HasSelection || IsReadingHistory)) { ReturnToLive(); return true; }

        // 中文输入法正在组合拼音/候选词（无 Ctrl/Alt）时交还给 IME，避免退格/回车/方向键误入终端。
        if (rawKey == Key.ImeProcessed && !ctrl && !alt) return false;

        // 保留系统级窗口快捷键（Alt+F4 关闭窗口、Alt+Space 系统菜单）。
        if (alt && !ctrl && !shift && key is Key.F4 or Key.Space) return false;

        var terminalModifiers = (ctrl ? TerminalModifiers.Control : 0) | (shift ? TerminalModifiers.Shift : 0) | (alt ? TerminalModifiers.Alt : 0);
        var applicationCursor = Applied?.ApplicationCursor == true;
        TerminalKey? special = key switch
        {
            Key.Up => TerminalKey.Up, Key.Down => TerminalKey.Down, Key.Left => TerminalKey.Left, Key.Right => TerminalKey.Right,
            Key.Home => TerminalKey.Home, Key.End => TerminalKey.End, Key.Insert => TerminalKey.Insert, Key.Delete => TerminalKey.Delete,
            Key.Back => TerminalKey.Backspace, Key.Enter => TerminalKey.Enter, Key.Tab => TerminalKey.Tab,
            Key.PageUp => TerminalKey.PageUp, Key.PageDown => TerminalKey.PageDown,
            Key.F1 => TerminalKey.F1, Key.F2 => TerminalKey.F2, Key.F3 => TerminalKey.F3, Key.F4 => TerminalKey.F4,
            Key.F5 => TerminalKey.F5, Key.F6 => TerminalKey.F6, Key.F7 => TerminalKey.F7, Key.F8 => TerminalKey.F8,
            Key.F9 => TerminalKey.F9, Key.F10 => TerminalKey.F10, Key.F11 => TerminalKey.F11, Key.F12 => TerminalKey.F12,
            _ => null
        };
        byte[]? bytes = special is { } terminalKey ? TerminalInput.Key(terminalKey, applicationCursor, terminalModifiers) : key == Key.Escape ? (alt ? [0x1b, 0x1b] : [0x1b]) : null;
        // Ctrl+C 只写 0x03；它不是停止命令，也不结束 Job 或 ssh.exe。
        if (bytes is null && modifiers == ModifierKeys.Control && key is >= Key.A and <= Key.Z && key != Key.V)
            bytes = [(byte)(1 + (int)key - (int)Key.A)];
        // Alt+字母 / Alt+. 在 readline 与 Claude/Codex/OpenCode 提示行用于按词跳转/删词，避免落入 WPF 系统菜单蜂鸣。
        if (bytes is null && alt && !ctrl && key is >= Key.A and <= Key.Z)
            bytes = [0x1B, (byte)((shift ? 'A' : 'a') + ((int)key - (int)Key.A))];
        if (bytes is null && alt && !ctrl && key == Key.OemPeriod)
            bytes = [0x1B, (byte)(shift ? '>' : '.')];
        if (bytes is null) return false;
        ReturnToLive();
        UserInteracted?.Invoke();
        Input?.Invoke(bytes);
        return true;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (HandleKeyCommand(e.Key, e.ImeProcessedKey, e.SystemKey, Keyboard.Modifiers))
            e.Handled = true;
    }

    private void OnPreviewTextInputStart(object sender, TextCompositionEventArgs e)
    {
        imeCompositionText = e.TextComposition.CompositionText;
        UpdateImeWindowPosition(force: true);
        InvalidateVisual();
    }

    private void OnPreviewTextInputUpdate(object sender, TextCompositionEventArgs e)
    {
        imeCompositionText = e.TextComposition.CompositionText;
        UpdateImeWindowPosition(force: true);
        InvalidateVisual();
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        imeCompositionText = null;
        UpdateImeWindowPosition();
        InvalidateVisual();
        if (string.IsNullOrEmpty(e.Text)) return;
        var sanitized = TerminalInput.Paste(e.Text);
        if (sanitized is null || sanitized.Length == 0) { e.Handled = true; return; }
        e.Handled = true;
        ReturnToLive();
        UserInteracted?.Invoke();
        Input?.Invoke(sanitized);
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        InvalidateVisual();
        LayoutUpdated += OnImeLayoutUpdated;
        UpdateImeWindowPosition(force: true);
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        LayoutUpdated -= OnImeLayoutUpdated;
        lastImePosition = null;
        imeCompositionText = null;
        InvalidateVisual();
        base.OnLostKeyboardFocus(e);
    }

    private void OnImeLayoutUpdated(object? sender, EventArgs e) => UpdateImeWindowPosition();

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (IsKeyboardFocused) UpdateImeWindowPosition(force: true);
    }

    public bool ShouldForwardMouseToPty(ModifierKeys modifiers) =>
        Applied is { MouseMode: > 0, ExitCode: null } && !IsReadingHistory && !modifiers.HasFlag(ModifierKeys.Shift);

    public bool ForwardMouseButton(TerminalMouseButton button, TerminalMouseAction action, Point position, ModifierKeys modifiers)
    {
        if (Applied is not { } snapshot) return false;
        var (col, row) = MouseGridCell1Based(position);
        lastPtyMouseCell = (col, row);
        var bytes = TerminalInput.Mouse(button, action, col, row, snapshot.SgrMouse, ToTerminalModifiers(modifiers));
        if (bytes.Length == 0) return false;
        Input?.Invoke(bytes);
        return true;
    }

    public bool HandleRightClick(Point position, ModifierKeys modifiers)
    {
        UpdateHoveredLink(position, modifiers);
        if (modifiers.HasFlag(ModifierKeys.Shift)) return false;
        if (HasSelection) { CopyRequested?.Invoke(); ClearSelection(); return true; }
        PasteRequested?.Invoke();
        return true;
    }

    internal void UpdateHoveredLink(Point position, ModifierKeys modifiers)
    {
        var cells = DisplayCells;
        if (cells.Length == 0 || DisplayColumns <= 0) { ClearHoveredUrl(); return; }
        var col = (int)(position.X / CurrentCellWidth);
        var row = (int)(position.Y / CurrentCellHeight);
        if (col < 0 || col >= DisplayColumns || row < 0 || row >= DisplayRows) { ClearHoveredUrl(); return; }
        var found = TerminalText.FindLinkAt(cells, DisplayColumns, row * DisplayColumns + col,
            modifiers.HasFlag(ModifierKeys.Control) ? ResolveLocalPath : null);
        if (HoveredLink == found) return;
        HoveredLink = found;
        Cursor = found.HasValue ? Cursors.Hand : ShouldForwardMouseToPty(modifiers) ? Cursors.Arrow : Cursors.IBeam;
        ToolTip = found is { } hit ? hit.Target + (hit.Kind == TerminalLinkKind.ExternalUrl ? "\nCtrl + 左键在浏览器打开" : "\nCtrl + 左键打开文件位置") : null;
        InvalidateVisual();
    }

    private void ClearHoveredUrl()
    {
        if (HoveredLink is null) return;
        HoveredLink = null;
        ToolTip = null;
        Cursor = ShouldForwardMouseToPty(Keyboard.Modifiers) ? Cursors.Arrow : Cursors.IBeam;
        InvalidateVisual();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            AdjustZoom(e.Delta > 0 ? 10 : -10);
            return;
        }
        if (ShouldForwardMouseToPty(Keyboard.Modifiers))
        {
            var button = e.Delta > 0 ? TerminalMouseButton.WheelUp : TerminalMouseButton.WheelDown;
            e.Handled = ForwardMouseButton(button, TerminalMouseAction.Wheel, e.GetPosition(this), Keyboard.Modifiers);
            return;
        }
        var newest = FirstLine + HistoryLines;
        var target = Math.Clamp(TopLine + (e.Delta > 0 ? -3 : 3), FirstLine, newest);
        if (target == TopLine && (target != newest || !IsReadingHistory || e.Delta > 0)) return;
        e.Handled = true;
        ScrollTo(target);
    }

    private int CellBoundary(Point position) => Math.Clamp((int)(position.Y / CurrentCellHeight), 0, DisplayRows - 1) * DisplayColumns + Math.Clamp((int)Math.Round(position.X / CurrentCellWidth), 0, DisplayColumns);

    private int CellIndexAt(Point position)
    {
        var cells = DisplayCells;
        if (cells.Length == 0) return 0;
        var row = Math.Clamp((int)(position.Y / CurrentCellHeight), 0, Math.Max(0, DisplayRows - 1));
        var col = Math.Clamp((int)(position.X / CurrentCellWidth), 0, Math.Max(0, DisplayColumns - 1));
        return Math.Clamp(row * DisplayColumns + col, 0, cells.Length - 1);
    }

    private (int Column1Based, int Row1Based) MouseGridCell1Based(Point position)
    {
        var col = Math.Clamp((int)(position.X / CurrentCellWidth) + 1, 1, Math.Max(1, DisplayColumns));
        var row = Math.Clamp((int)(position.Y / CurrentCellHeight) + 1, 1, Math.Max(1, DisplayRows));
        return (col, row);
    }

    private static TerminalModifiers ToTerminalModifiers(ModifierKeys modifiers) =>
        (modifiers.HasFlag(ModifierKeys.Shift) ? TerminalModifiers.Shift : 0) |
        (modifiers.HasFlag(ModifierKeys.Alt) ? TerminalModifiers.Alt : 0) |
        (modifiers.HasFlag(ModifierKeys.Control) ? TerminalModifiers.Control : 0);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        UserInteracted?.Invoke();
        var position = e.GetPosition(this);
        UpdateHoveredLink(position, Keyboard.Modifiers);
        if (Keyboard.Modifiers == ModifierKeys.Control && HoveredLink is { } link)
        {
            OpenLinkRequested?.Invoke(link);
            e.Handled = true;
            return;
        }
        if (ShouldForwardMouseToPty(Keyboard.Modifiers))
        {
            ForwardMouseButton(TerminalMouseButton.Left, TerminalMouseAction.Press, position, Keyboard.Modifiers);
            ptyMouseDragging = true;
            ptyMouseButton = TerminalMouseButton.Left;
            CaptureMouse();
            e.Handled = true;
            return;
        }
        if (e.ClickCount >= 3)
        {
            SelectLineAt(position);
            selectionGranularity = 2;
            dragOriginRange = (selectionAnchor, selectionEnd);
        }
        else if (e.ClickCount == 2)
        {
            SelectWordAt(position);
            selectionGranularity = 1;
            dragOriginRange = (selectionAnchor, selectionEnd);
        }
        else if (Keyboard.Modifiers == ModifierKeys.Shift && selectedCells is not null)
        {
            selectionEnd = CellBoundary(position);
            InvalidateVisual();
        }
        else
        {
            ClearSelection();
            var index = CellBoundary(position);
            Select(index, index);
            selectionGranularity = 0;
            dragOriginRange = (index, index);
        }
        selecting = true;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var position = e.GetPosition(this);
        if (ptyMouseDragging)
        {
            if (Applied is { MouseMode: 1002 or 1003 } && e.LeftButton == MouseButtonState.Pressed)
            {
                var cell = MouseGridCell1Based(position);
                if (cell != lastPtyMouseCell)
                    ForwardMouseButton(ptyMouseButton, TerminalMouseAction.Drag, position, Keyboard.Modifiers);
            }
            return;
        }
        if (selecting && e.LeftButton == MouseButtonState.Pressed)
        {
            if (selectedCells is null) return;
            if (selectionGranularity == 1)
            {
                var current = TerminalText.WordRange(selectedCells, selectedColumns, CellIndexAt(position));
                selectionAnchor = current.Start < dragOriginRange.Start ? dragOriginRange.End : dragOriginRange.Start;
                selectionEnd = current.Start < dragOriginRange.Start ? current.Start : current.End;
            }
            else if (selectionGranularity == 2)
            {
                var current = TerminalText.LineRange(selectedCells, selectedColumns, CellIndexAt(position));
                selectionAnchor = current.Start < dragOriginRange.Start ? dragOriginRange.End : dragOriginRange.Start;
                selectionEnd = current.Start < dragOriginRange.Start ? current.Start : current.End;
            }
            else selectionEnd = CellBoundary(position);
            InvalidateVisual();
            return;
        }
        if (Applied is { MouseMode: 1003 } && ShouldForwardMouseToPty(Keyboard.Modifiers))
        {
            var cell = MouseGridCell1Based(position);
            if (cell != lastPtyMouseCell)
                ForwardMouseButton(TerminalMouseButton.None, TerminalMouseAction.Motion, position, Keyboard.Modifiers);
        }
        UpdateHoveredLink(position, Keyboard.Modifiers);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        ClearHoveredUrl();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (ptyMouseDragging)
        {
            ptyMouseDragging = false;
            ReleaseMouseCapture();
            ForwardMouseButton(ptyMouseButton, TerminalMouseAction.Release, e.GetPosition(this), Keyboard.Modifiers);
            ptyMouseButton = TerminalMouseButton.None;
            e.Handled = true;
            return;
        }
        selecting = false;
        ReleaseMouseCapture();
        if (!HasSelection) ClearSelection();
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        suppressNextContextMenu = false;
        if (ShouldForwardMouseToPty(Keyboard.Modifiers))
        {
            ForwardMouseButton(TerminalMouseButton.Right, TerminalMouseAction.Press, e.GetPosition(this), Keyboard.Modifiers);
            ptyRightPressed = true;
            suppressNextContextMenu = true;
            e.Handled = true;
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        if (ptyRightPressed)
        {
            ptyRightPressed = false;
            ForwardMouseButton(TerminalMouseButton.Right, TerminalMouseAction.Release, e.GetPosition(this), Keyboard.Modifiers);
            suppressNextContextMenu = true;
            e.Handled = true;
            return;
        }
        if (HandleRightClick(e.GetPosition(this), Keyboard.Modifiers))
        {
            suppressNextContextMenu = true;
            e.Handled = true;
        }
    }

    protected override void OnContextMenuOpening(ContextMenuEventArgs e)
    {
        if (suppressNextContextMenu)
        {
            suppressNextContextMenu = false;
            e.Handled = true;
            return;
        }
        base.OnContextMenuOpening(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        selecting = false;
        ptyMouseDragging = false;
        base.OnLostMouseCapture(e);
    }

    // 多行仅在应用协商括号粘贴或用户确认后发送。
    public bool Paste(string text, bool confirmedMultiline = false)
    {
        var sanitized = TerminalInput.Paste(text, Applied?.BracketedPaste == true, confirmedMultiline);
        if (sanitized is null) { RejectedPaste = TerminalInput.MultilinePasteRejected; return false; }
        RejectedPaste = null;
        ResumeInput();
        if (sanitized.Length > 0) Input?.Invoke(sanitized);
        return true;
    }

    internal void ResumeInput()
    {
        ReturnToLive();
        UserInteracted?.Invoke();
    }

    internal static bool HandleFileDragOver(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return false;
        e.Effects = e.AllowedEffects & DragDropEffects.Copy;
        e.Handled = true;
        return true;
    }

    internal bool HandleFileDrop(DragEventArgs e)
    {
        if (!HandleFileDragOver(e)) return false;
        if (e.Effects == DragDropEffects.Copy && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            Focus();
            FilesDropped?.Invoke(paths);
        }
        return true;
    }

    protected override void OnPreviewDragOver(DragEventArgs e)
    {
        if (!HandleFileDragOver(e)) base.OnPreviewDragOver(e);
    }

    protected override void OnPreviewDrop(DragEventArgs e)
    {
        if (!HandleFileDrop(e)) base.OnPreviewDrop(e);
    }

    private void UpdateImeWindowPosition(bool force = false)
    {
        try
        {
            if (!IsKeyboardFocused || Applied is not { } snapshot || PresentationSource.FromVisual(this) is not HwndSource source || source.Handle == IntPtr.Zero || source.RootVisual is null) return;
            var cw = CurrentCellWidth; var ch = CurrentCellHeight;
            var cell = new Rect(snapshot.CursorColumn * cw, snapshot.CursorRow * ch, cw, ch);
            var pixels = TransformToAncestor(source.RootVisual).TransformBounds(cell);
            pixels.Transform(source.CompositionTarget?.TransformToDevice ?? Matrix.Identity);
            static int Pixel(double value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);
            var x = Pixel(pixels.Left); var y = Pixel(pixels.Top);
            var bounds = new Int32Rect(x, y, Pixel(pixels.Right) - x, Pixel(pixels.Bottom) - y);
            if (!force && lastImePosition == (source.Handle, bounds)) return;
            lastImePosition = (source.Handle, bounds);
            var himc = ImmGetContext(source.Handle);
            if (himc == IntPtr.Zero) return;
            try
            {
                var comp = new CompositionForm
                {
                    dwStyle = CfsPoint,
                    ptCurrentPos = new Win32Point { X = bounds.X, Y = bounds.Y }
                };
                _ = ImmSetCompositionWindow(himc, ref comp);
                var cand = new CandidateForm
                {
                    dwIndex = 0,
                    dwStyle = CfsExclude,
                    ptCurrentPos = new Win32Point { X = bounds.X, Y = bounds.Y + bounds.Height },
                    rcArea = new Win32Rect
                    {
                        Left = bounds.X, Top = bounds.Y, Right = bounds.X + bounds.Width, Bottom = bounds.Y + bounds.Height
                    }
                };
                _ = ImmSetCandidateWindow(himc, ref cand);
            }
            finally { _ = ImmReleaseContext(source.Handle, himc); }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    private const uint CfsPoint = 0x0002;
    private const uint CfsExclude = 0x0080;

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompositionForm
    {
        public uint dwStyle;
        public Win32Point ptCurrentPos;
        public Win32Rect rcArea;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CandidateForm
    {
        public uint dwIndex;
        public uint dwStyle;
        public Win32Point ptCurrentPos;
        public Win32Rect rcArea;
    }

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

    [DllImport("imm32.dll")]
    private static extern bool ImmSetCompositionWindow(IntPtr hIMC, ref CompositionForm lpCompForm);

    [DllImport("imm32.dll")]
    private static extern bool ImmSetCandidateWindow(IntPtr hIMC, ref CandidateForm lpCandidate);

    private static Brush Frozen(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private static Brush FrozenArgb(byte alpha, byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        brush.Freeze();
        return brush;
    }
}
