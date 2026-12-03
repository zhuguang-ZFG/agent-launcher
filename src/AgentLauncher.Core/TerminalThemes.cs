namespace AgentLauncher.Core;

// Presentation only: snapshots keep ANSI indices and exact extended colors unchanged.
public sealed class TerminalPalette
{
    private readonly uint[] ansi;
    public string Id { get; }
    public string Name { get; }
    public uint Background { get; }
    public uint Cursor { get; }
    public uint Selection { get; }
    public uint Search { get; }
    public uint Link { get; }
    public uint ImeSurface { get; }

    internal TerminalPalette(string id, string name, uint background, uint cursor, uint selection, uint search, uint link, uint imeSurface, uint[] colors)
    {
        Id = id; Name = name; Background = background; Cursor = cursor; Selection = selection;
        Search = search; Link = link; ImeSurface = imeSurface; ansi = colors;
    }

    public uint Ansi(int index) => ansi[index & 15];
    public static (byte R, byte G, byte B) Rgb(uint color) => ((byte)(color >> 16), (byte)(color >> 8), (byte)color);

    public (byte R, byte G, byte B) Resolve(uint extended, byte index, bool isBackground, bool explicitBackground = false)
    {
        if ((extended & TerminalColor.KindMask) == TerminalColor.RgbTag
            || (extended & TerminalColor.KindMask) == TerminalColor.Index256Tag && (extended & 255) >= 16)
            return TerminalColor.Resolve(extended, index, isBackground, explicitBackground);
        if ((extended & TerminalColor.KindMask) == TerminalColor.Index256Tag) return Rgb(Ansi((int)extended));
        return Rgb(isBackground && index == 0 && !explicitBackground ? Background : Ansi(index));
    }
}

public static class TerminalThemes
{
    public static TerminalPalette Slate { get; } = new("slate", "墨蓝灰", 0x161B26, 0xA6C4FF, 0x527FB8, 0xE7C17A, 0x82AAFF, 0x252F40,
    [
        0x222B3A, 0xF08080, 0x8ACB88, 0xE7C17A, 0x82AAFF, 0xC6A0E8, 0x78C8D4, 0xD8E2F0,
        0x76859B, 0xF59B9B, 0xB1DF9B, 0xF1D597, 0xA6C4FF, 0xDCB9F3, 0xA1DDE5, 0xF2F5FA
    ]);
    public static TerminalPalette Light { get; } = new("light", "柔和浅色", 0xF4F6FA, 0x255CB5, 0x89B0E6, 0xECC45E, 0x255CB5, 0xE6ECF5,
    [
        0x253047, 0xB52C3D, 0x246C38, 0x805D10, 0x255CB5, 0x7950A3, 0x156B78, 0x303C50,
        0x677286, 0xC23044, 0x287640, 0x8A6208, 0x2C64C5, 0x8751AB, 0x147582, 0x46536A
    ]);
    public static TerminalPalette Classic { get; } = new("classic", "经典黑", 0x121212, 0xE5E5E5, 0x4682DC, 0xFFD228, 0x4FA3FF, 0x262B36,
    [
        0x1E1E1E, 0xCD3131, 0x0DBC79, 0xE5E510, 0x2472C8, 0xBC3FBC, 0x11A8CD, 0xE5E5E5,
        0x666666, 0xF14C4C, 0x23D18B, 0xF5F543, 0x3B8EEA, 0xD670D6, 0x29B8DB, 0xFFFFFF
    ]);

    public static bool IsKnown(string? id) => id is "slate" or "light" or "classic";
    public static TerminalPalette Get(string? id) => id switch { "light" => Light, "classic" => Classic, _ => Slate };
}
