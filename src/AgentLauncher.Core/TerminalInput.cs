using System.Text;

namespace AgentLauncher.Core;

public enum TerminalKey
{
    Up, Down, Right, Left, Home, End, Insert, Delete, Backspace, Enter, Tab, PageUp, PageDown,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12
}
[Flags]
public enum TerminalModifiers { None = 0, Shift = 1, Alt = 2, Control = 4 }
public enum TerminalMouseButton { Left = 0, Middle = 1, Right = 2, None = 3, WheelUp = 64, WheelDown = 65 }
public enum TerminalMouseAction { Press, Release, Drag, Motion, Wheel }

// 键盘字节、xterm 修饰键参数，以及协商/确认后的粘贴清洗规则。
public static class TerminalInput
{
    public const string MultilinePasteRejected = "多行粘贴已拒绝，避免一次送入多条命令";
    public const byte InterruptByte = 0x03;

    public static byte[] Key(TerminalKey key, bool applicationCursor, TerminalModifiers modifiers = TerminalModifiers.None)
    {
        if (key == TerminalKey.Tab && modifiers.HasFlag(TerminalModifiers.Control)) return []; // 标签导航由 UI 消费。
        if (key == TerminalKey.Tab && modifiers.HasFlag(TerminalModifiers.Shift)) return Esc('[', 'Z');
        if (key == TerminalKey.Backspace)
        {
            var erase = modifiers.HasFlag(TerminalModifiers.Control) ? (byte)0x08 : (byte)0x7F;
            return modifiers.HasFlag(TerminalModifiers.Alt) ? [0x1B, erase] : [erase];
        }
        if (key == TerminalKey.Enter)
            return modifiers.HasFlag(TerminalModifiers.Alt) ? [0x1B, 0x0D] : [0x0D];
        if (modifiers != TerminalModifiers.None)
        {
            var final = key switch
            {
                TerminalKey.Up => 'A', TerminalKey.Down => 'B', TerminalKey.Right => 'C', TerminalKey.Left => 'D',
                TerminalKey.Home => 'H', TerminalKey.End => 'F',
                TerminalKey.F1 => 'P', TerminalKey.F2 => 'Q', TerminalKey.F3 => 'R', TerminalKey.F4 => 'S',
                _ => '\0'
            };
            var parameter = 1 + (int)modifiers;
            if (final != '\0') return Encoding.ASCII.GetBytes($"\u001b[1;{parameter}{final}");
            var number = TildeCode(key);
            if (number != 0) return Encoding.ASCII.GetBytes($"\u001b[{number};{parameter}~");
        }
        var tilde = TildeCode(key);
        if (tilde != 0) return Encoding.ASCII.GetBytes($"\u001b[{tilde}~");
        return key switch
        {
            TerminalKey.Up => applicationCursor ? Esc('O', 'A') : Esc('[', 'A'),
            TerminalKey.Down => applicationCursor ? Esc('O', 'B') : Esc('[', 'B'),
            TerminalKey.Right => applicationCursor ? Esc('O', 'C') : Esc('[', 'C'),
            TerminalKey.Left => applicationCursor ? Esc('O', 'D') : Esc('[', 'D'),
            TerminalKey.Home => applicationCursor ? Esc('O', 'H') : Esc('[', 'H'),
            TerminalKey.End => applicationCursor ? Esc('O', 'F') : Esc('[', 'F'),
            TerminalKey.F1 => Esc('O', 'P'),
            TerminalKey.F2 => Esc('O', 'Q'),
            TerminalKey.F3 => Esc('O', 'R'),
            TerminalKey.F4 => Esc('O', 'S'),
            TerminalKey.Tab => [0x09],
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
    }

    private static int TildeCode(TerminalKey key) => key switch
    {
        TerminalKey.Insert => 2,
        TerminalKey.Delete => 3,
        TerminalKey.PageUp => 5,
        TerminalKey.PageDown => 6,
        TerminalKey.F5 => 15,
        TerminalKey.F6 => 17,
        TerminalKey.F7 => 18,
        TerminalKey.F8 => 19,
        TerminalKey.F9 => 20,
        TerminalKey.F10 => 21,
        TerminalKey.F11 => 23,
        TerminalKey.F12 => 24,
        _ => 0
    };

    // Ctrl+C 只写一个字节；它不结束 Job，也不结束 ssh.exe。
    public static byte[] Interrupt() => [InterruptByte];

    // 将拖入或粘贴的本地文件路径转为单行安全参数串（含空白或特殊元字符时双引号包裹，末尾留空格且绝不附带回车）。
    public static string FormatShellPaths(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var builder = new StringBuilder();
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var token = raw.Any(char.IsControl) ? string.Concat(raw.Where(ch => !char.IsControl(ch))) : raw;
            if (string.IsNullOrWhiteSpace(token)) continue;
            if (token.Any(ch => char.IsWhiteSpace(ch) || "\"&|<>()[]{}^=;!'+,`~$".Contains(ch)))
                AppendQuotedPath(builder, token);
            else
                builder.Append(token);
            builder.Append(' ');
        }
        return builder.ToString();
    }

    private static void AppendQuotedPath(StringBuilder output, string path)
    {
        output.Append('"');
        var backslashes = 0;
        foreach (var ch in path)
        {
            if (ch == '\\') { backslashes++; continue; }
            // Windows argv consumes pairs of backslashes before a literal or closing quote.
            output.Append('\\', ch == '"' ? backslashes * 2 + 1 : backslashes).Append(ch);
            backslashes = 0;
        }
        output.Append('\\', backslashes * 2).Append('"');
    }

    public static bool RequiresPasteConfirmation(string text, bool bracketedPaste) => !bracketedPaste && (text.Contains('\n') || text.Contains('\r'));

    // 未协商 bracketed paste 时，多行必须由用户确认；清洗后才添加可信包裹，剪贴板无法提前关闭它。
    public static byte[]? Paste(string text, bool bracketedPaste = false, bool confirmedMultiline = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (RequiresPasteConfirmation(text, bracketedPaste) && !confirmedMultiline) return null;
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var kept = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var value = text[index];
            if (value is '\u001b' or '\u009b' or '\u009d')
            {
                if (value == '\u009d' || index + 1 < text.Length && text[index + 1] == ']')
                {
                    index += value == '\u009d' ? 1 : 2;
                    while (index < text.Length)
                    {
                        if (text[index] is '\u0007' or '\u009c') break;
                        if (text[index] == '\u001b' && index + 1 < text.Length && text[index + 1] == '\\') { index++; break; }
                        index++;
                    }
                    continue;
                }
                if (value == '\u009b' || index + 1 < text.Length && text[index + 1] == '[')
                {
                    index += value == '\u009b' ? 1 : 2;
                    while (index < text.Length && text[index] is not (>= '\u0040' and <= '\u007e')) index++;
                    continue;
                }
                index++;  // 其他 ESC：丢掉 ESC 和下一字节
                continue;
            }
            if (value == '\n') { kept.Append(bracketedPaste ? '\n' : '\r'); continue; }
            if (value == '\t') { kept.Append(value); continue; }
            if (value < '\u0020' || value is >= '\u007F' and <= '\u009F') continue;
            kept.Append(value);
        }
        return Encoding.UTF8.GetBytes(bracketedPaste ? "\u001b[200~" + kept + "\u001b[201~" : kept.ToString());
    }

    public static byte[] Mouse(TerminalMouseButton button, TerminalMouseAction action, int column1Based, int row1Based, bool sgr, TerminalModifiers modifiers = TerminalModifiers.None)
    {
        column1Based = Math.Max(1, column1Based);
        row1Based = Math.Max(1, row1Based);
        var code = action == TerminalMouseAction.Release && !sgr ? 3 : (int)button;
        if (action is TerminalMouseAction.Drag or TerminalMouseAction.Motion) code += 32;
        if (modifiers.HasFlag(TerminalModifiers.Shift)) code += 4;
        if (modifiers.HasFlag(TerminalModifiers.Alt)) code += 8;
        if (modifiers.HasFlag(TerminalModifiers.Control)) code += 16;
        if (sgr)
        {
            var suffix = action == TerminalMouseAction.Release ? 'm' : 'M';
            return Encoding.ASCII.GetBytes($"\u001b[<{code};{column1Based};{row1Based}{suffix}");
        }
        if (column1Based > 223 || row1Based > 223 || code > 223) return [];
        return [0x1B, (byte)'[', (byte)'M', (byte)(32 + code), (byte)(32 + column1Based), (byte)(32 + row1Based)];
    }

    private static byte[] Esc(char introducer, char final) => [0x1B, (byte)introducer, (byte)final];
}
