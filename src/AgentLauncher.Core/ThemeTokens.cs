namespace AgentLauncher.Core;

public sealed record ThemePalette(
    string Page,
    string Surface,
    string Header,
    string Line,
    string Ink,
    string Muted,
    string Accent,
    string StatusOk,
    string StatusWait,
    string StatusBad);

public static class ThemeTokens
{
    public static ThemePalette Dark { get; } = new(
        "#0D1117", "#161B22", "#1C2128", "#30363D", "#E6EDF3", "#8B949E",
        "#2F81F7", "#3FB950", "#D29922", "#F85149");

    public static ThemePalette Light { get; } = new(
        "#F6F8FA", "#FFFFFF", "#F6F8FA", "#D0D7DE", "#1F2328", "#656D76",
        "#0969DA", "#1A7F37", "#9A6700", "#CF222E");
}