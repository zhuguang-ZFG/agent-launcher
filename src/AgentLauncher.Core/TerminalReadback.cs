using System.Text;
using System.Text.Json.Serialization;

namespace AgentLauncher.Core;

public sealed record TerminalReadRequest(int RequestId, int TopLine, string? Search = null, bool Backward = false, int SearchColumn = -1)
{
    [JsonIgnore]
    public bool IsWellFormed => RequestId > 0 && TopLine >= 0 && SearchColumn is >= -1 and <= TerminalScreen.MaxColumns && (Search is null || Search.Length <= 256);
}

public sealed record TerminalReadback(int RequestId, ScreenId Active, int TopLine, int FirstLine, int HistoryLines,
    int Columns, int Rows, TerminalCell[] Cells, int MatchLine = -1, int MatchColumn = -1, int MatchLength = 0, string? Search = null)
{
    [JsonIgnore]
    public bool IsWellFormed => RequestId > 0 && Active is ScreenId.Primary or ScreenId.Alternate && Columns is > 0 and <= TerminalScreen.MaxColumns && Rows is > 0 and <= TerminalScreen.MaxRows &&
        HistoryLines is >= 0 and <= TerminalScreen.MaxScrollbackLines && FirstLine >= 0 && TopLine >= FirstLine && TopLine <= (long)FirstLine + HistoryLines &&
        Cells is not null && Cells.Length == Columns * Rows && Cells.All(cell => cell.Codepoint is >= 0 and <= 0x10ffff and not (>= 0xd800 and <= 0xdfff) &&
            cell.Width is >= 0 and <= 2 && cell.Foreground < 16 && cell.Background < 16 &&
            TerminalColor.IsValid(cell.ForegroundColor) && TerminalColor.IsValid(cell.BackgroundColor) && (cell.Style & ~TerminalStyle.Mask) == 0 &&
            (!cell.IsContinuation || cell.Codepoint == 0)) &&
        (Search is null || Search.Length <= 256) &&
        (MatchLine == -1 ? MatchColumn == -1 && MatchLength == 0 : !string.IsNullOrEmpty(Search) && MatchLine >= TopLine && MatchLine < (long)TopLine + Rows &&
            MatchColumn >= 0 && MatchColumn < Columns && MatchLength > 0 && MatchLength <= Columns - MatchColumn);
}

public static class TerminalText
{
    public static string ExtractLine(ReadOnlySpan<TerminalCell> cells)
    {
        var text = new StringBuilder();
        foreach (var cell in cells) if (!cell.IsContinuation) text.Append(cell.Codepoint == 0 ? " " : char.ConvertFromUtf32(cell.Codepoint));
        return text.ToString().TrimEnd();
    }

    public static int ColumnAt(ReadOnlySpan<TerminalCell> cells, int textOffset)
    {
        var offset = 0;
        for (var column = 0; column < cells.Length; column++)
        {
            var cell = cells[column];if (cell.IsContinuation) continue;
            if (offset >= textOffset) return column;
            offset += cell.Codepoint > 0xffff ? 2 : 1;
        }
        return cells.Length;
    }

    // UTF-16 长度与终端列数不同；选中任意半个中文格都复制完整字符。
    public static string Selection(TerminalCell[] cells, int columns, int anchor, int end)
    {
        var start = Math.Clamp(Math.Min(anchor, end), 0, cells.Length);
        var limit = Math.Clamp(Math.Max(anchor, end), 0, cells.Length);
        if (start == limit) return "";
        var text = new StringBuilder();
        for (var row = start / columns; row <= (limit - 1) / columns; row++)
        {
            var from = Math.Max(start, row * columns);var to = Math.Min(limit, (row + 1) * columns);
            if (from % columns > 0 && cells[from].IsContinuation) from--;
            if (row > start / columns) text.AppendLine();
            text.Append(ExtractLine(cells.AsSpan(from, to - from)));
        }
        return text.ToString();
    }

    public static (int Start, int End) WordRange(TerminalCell[] cells, int columns, int index)
    {
        if (cells is null || cells.Length == 0 || columns <= 0) return (0, 0);
        index = Math.Clamp(index, 0, cells.Length - 1);
        var rowStart = index / columns * columns;
        var rowEnd = Math.Min(cells.Length, rowStart + columns);
        if (index > rowStart && cells[index].IsContinuation) index--;
        var kind = ClassifyWordCell(cells[index].Codepoint);
        var start = index;
        while (start > rowStart)
        {
            var prev = start - 1;
            if (prev > rowStart && cells[prev].IsContinuation) prev--;
            if (ClassifyWordCell(cells[prev].Codepoint) != kind) break;
            start = prev;
        }
        var end = index + Math.Max(1, cells[index].Width);
        while (end < rowEnd)
        {
            if (cells[end].IsContinuation) { end++; continue; }
            if (ClassifyWordCell(cells[end].Codepoint) != kind) break;
            end += Math.Max(1, cells[end].Width);
        }
        return (start, Math.Min(end, rowEnd));
    }

    public static (int Start, int End) LineRange(TerminalCell[] cells, int columns, int index)
    {
        if (cells is null || cells.Length == 0 || columns <= 0) return (0, 0);
        index = Math.Clamp(index, 0, cells.Length - 1);
        var rowStart = index / columns * columns;
        var rowEnd = Math.Min(cells.Length, rowStart + columns);
        while (rowEnd > rowStart && cells[rowEnd - 1].Codepoint == 0 && !cells[rowEnd - 1].IsContinuation) rowEnd--;
        return (rowStart, rowEnd);
    }

    public static bool IsSafeExternalUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) && url.Length <= 2048
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && !string.IsNullOrEmpty(uri.Host);

    public static (string Url, int StartIndex, int EndIndex)? FindUrlAt(TerminalCell[] cells, int columns, int index)
    {
        if (cells is null || cells.Length == 0 || columns <= 0 || (uint)index >= (uint)cells.Length) return null;
        var rows = cells.Length / columns;
        if (rows <= 0) return null;
        if (index % columns > 0 && cells[index].IsContinuation) index--;
        if (cells[index].Codepoint == 0) return null;

        var targetRow = index / columns;
        var startRow = targetRow;
        while (startRow > 0 && RowTouchesRightEdge(cells, columns, startRow - 1)) startRow--;
        var endRow = targetRow;
        while (endRow + 1 < rows && RowTouchesRightEdge(cells, columns, endRow)) endRow++;

        var chars = new StringBuilder((endRow - startRow + 1) * columns);
        var cellStarts = new List<int>((endRow - startRow + 1) * columns);
        var cellEnds = new List<int>((endRow - startRow + 1) * columns);
        var targetCharIndex = -1;

        for (var cellIndex = startRow * columns; cellIndex < (endRow + 1) * columns; cellIndex++)
        {
            var cell = cells[cellIndex];
            if (cell.IsContinuation) continue;
            var str = cell.Codepoint == 0 ? " " : char.ConvertFromUtf32(cell.Codepoint);
            var spanEnd = Math.Min(cells.Length, cellIndex + Math.Max(1, cell.Width));
            if (cellIndex == index) targetCharIndex = chars.Length;
            foreach (var ch in str)
            {
                chars.Append(ch);
                cellStarts.Add(cellIndex);
                cellEnds.Add(spanEnd);
            }
        }
        if (targetCharIndex < 0) return null;

        var text = chars.ToString();
        var scan = 0;
        while (scan < text.Length)
        {
            var http = text.IndexOf("http://", scan, StringComparison.OrdinalIgnoreCase);
            var https = text.IndexOf("https://", scan, StringComparison.OrdinalIgnoreCase);
            var matchStart = http < 0 ? https : https < 0 ? http : Math.Min(http, https);
            if (matchStart < 0) break;

            var matchEnd = matchStart;
            while (matchEnd < text.Length && IsUrlBodyChar(text[matchEnd])) matchEnd++;
            matchEnd = TrimUrlTrailingPunctuation(text, matchStart, matchEnd);

            if (targetCharIndex >= matchStart && targetCharIndex < matchEnd)
            {
                var candidate = text[matchStart..matchEnd];
                return IsSafeExternalUrl(candidate) ? (candidate, cellStarts[matchStart], cellEnds[matchEnd - 1]) : null;
            }
            scan = Math.Max(matchStart + 1, matchEnd);
        }
        return null;
    }

    private static bool RowTouchesRightEdge(TerminalCell[] cells, int columns, int row)
    {
        var last = cells[(row + 1) * columns - 1];
        if (last.IsContinuation) last = cells[(row + 1) * columns - 2];
        return last.Codepoint > ' ';
    }

    private static bool IsUrlBodyChar(char ch) =>
        ch > ' ' && ch < 0x7F && ch is not ('<' or '>' or '"' or '\'' or '`');

    private static int TrimUrlTrailingPunctuation(string text, int start, int end)
    {
        while (end > start)
        {
            var ch = text[end - 1];
            if (ch is '.' or ',' or ';' or ':' or '!' or '?') { end--; continue; }
            if (ch == ')' && CountChar(text, start, end, ')') > CountChar(text, start, end, '(')) { end--; continue; }
            if (ch == ']' && CountChar(text, start, end, ']') > CountChar(text, start, end, '[')) { end--; continue; }
            if (ch == '}' && CountChar(text, start, end, '}') > CountChar(text, start, end, '{')) { end--; continue; }
            break;
        }
        return end;
    }

    private static int CountChar(string text, int start, int end, char target)
    {
        var count = 0;
        for (var i = start; i < end; i++) if (text[i] == target) count++;
        return count;
    }

    private static int ClassifyWordCell(int codepoint)
    {
        if (codepoint <= ' ') return 0;
        if (TerminalScreen.DisplayWidth(codepoint) == 2) return 2;
        if (codepoint <= 0x10FFFF && Rune.TryCreate(codepoint, out var rune) && Rune.IsLetterOrDigit(rune)) return 1;
        return codepoint is '_' or '-' or '.' or '/' or '\\' or ':' or '@' or '~' or '+' ? 1 : 3;
    }
}
