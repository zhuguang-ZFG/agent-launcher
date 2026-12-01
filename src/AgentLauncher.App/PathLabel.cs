using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using AgentLauncher.Core;

namespace AgentLauncher.App;

/// <summary>
/// One-line path label that elides middle folders, so the drive and the project folder both stay readable.
/// The full path stays in the tooltip and automation help text; callers must not read the shortened text back.
/// Bind only labels whose width comes from their container (stretch layout), never from their own text.
/// </summary>
internal static class PathLabel
{
    internal static void Bind(TextBlock label, string path)
    {
        label.Text = path;
        label.ToolTip = path.Length > 0 ? path : null;
        AutomationProperties.SetHelpText(label, path);
        label.TextWrapping = TextWrapping.NoWrap;
        // End trimming remains the fallback when even the root, an ellipsis and the final folder do not fit.
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.SizeChanged += (_, e) => { if (e.WidthChanged) Fit(label, path); };
    }

    private static void Fit(TextBlock label, string path)
    {
        var width = label.ActualWidth - 1;
        if (width <= 0 || path.Length == 0) return;
        var typeface = new Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch);
        var mode = TextOptions.GetTextFormattingMode(label);
        var pixelsPerDip = VisualTreeHelper.GetDpi(label).PixelsPerDip;
        bool Fits(string candidate) => new FormattedText(candidate, CultureInfo.CurrentUICulture, label.FlowDirection, typeface,
            label.FontSize, Brushes.Black, null, mode, pixelsPerDip).WidthIncludingTrailingWhitespace <= width;
        var shown = PathDisplay.Fit(path, Fits);
        if (!string.Equals(label.Text, shown, StringComparison.Ordinal)) label.Text = shown;
    }
}
