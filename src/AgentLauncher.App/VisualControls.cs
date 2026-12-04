using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace AgentLauncher.App;

public static class VisualControls
{
    public static Border CreateGaugeBar(string label, double percent, string rightText, string accentBrushKey = "Accent")
    {
        var clamped = double.IsNaN(percent) || double.IsInfinity(percent)
            ? 0d
            : Math.Clamp(percent, 0d, 100d);

        var card = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            SnapsToDevicePixels = true
        };
        card.SetResourceReference(Border.BackgroundProperty, "HeaderSurface");
        card.SetResourceReference(Border.BorderBrushProperty, "SubtleLine");

        var stack = new StackPanel();
        var header = new DockPanel { LastChildFill = true };

        var rightBlock = new TextBlock
        {
            Text = rightText,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            TextWrapping = TextWrapping.NoWrap
        };
        rightBlock.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(rightBlock, Dock.Right);
        header.Children.Add(rightBlock);

        var labelBlock = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        labelBlock.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        header.Children.Add(labelBlock);

        stack.Children.Add(header);

        var track = new Border
        {
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 6, 0, 0),
            ClipToBounds = true,
            SnapsToDevicePixels = true
        };
        track.SetResourceReference(Border.BackgroundProperty, "SubtleLine");

        if (clamped > 0d)
        {
            var barGrid = new Grid();
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(clamped, GridUnitType.Star) });
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100d - clamped, GridUnitType.Star) });

            var fill = new Border
            {
                CornerRadius = new CornerRadius(4),
                SnapsToDevicePixels = true
            };
            fill.SetResourceReference(Border.BackgroundProperty, accentBrushKey);
            Grid.SetColumn(fill, 0);
            barGrid.Children.Add(fill);
            track.Child = barGrid;
        }

        stack.Children.Add(track);
        card.Child = stack;
        return card;
    }

    public static Border CreateBadge(string text, string bgKey, string fgKey)
    {
        var badge = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true
        };
        badge.SetResourceReference(Border.BackgroundProperty, bgKey);

        var textBlock = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap
        };
        textBlock.SetResourceReference(TextBlock.ForegroundProperty, fgKey);

        badge.Child = textBlock;
        return badge;
    }

    public static StackPanel CreateLatencyIndicator(long? ms)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var dotBrushKey = ms switch
        {
            null or < 0 => "Muted",
            < 500 => "StatusOk",
            < 1500 => "StatusWait",
            _ => "StatusBad"
        };

        var dot = new Ellipse
        {
            Width = 8,
            Height = 8,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true
        };
        dot.SetResourceReference(Shape.FillProperty, dotBrushKey);

        var label = new TextBlock
        {
            Text = ms is null or < 0 ? "-- ms" : $"{ms.Value} ms",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, ms is null or < 0 ? "Muted" : "Ink");

        panel.Children.Add(dot);
        panel.Children.Add(label);
        return panel;
    }

    public static Border CreateInfoCard(
        string title,
        string subtitle,
        string badgeText,
        string badgeBgKey,
        string badgeFgKey,
        UIElement? body = null)
    {
        var card = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 14, 16, 14),
            SnapsToDevicePixels = true
        };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        card.SetResourceReference(UIElement.EffectProperty, "CardShadow");

        var root = new StackPanel();
        var header = new DockPanel { LastChildFill = true };

        var badge = CreateBadge(badgeText, badgeBgKey, badgeFgKey);
        badge.VerticalAlignment = VerticalAlignment.Top;
        badge.Margin = new Thickness(10, 0, 0, 0);
        DockPanel.SetDock(badge, Dock.Right);
        header.Children.Add(badge);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        titleStack.Children.Add(titleBlock);

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var subtitleBlock = new TextBlock
            {
                Text = subtitle,
                FontSize = 12,
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            subtitleBlock.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            titleStack.Children.Add(subtitleBlock);
        }

        header.Children.Add(titleStack);
        root.Children.Add(header);

        if (body is not null)
        {
            root.Children.Add(new Border
            {
                Margin = new Thickness(0, 10, 0, 0),
                Child = body
            });
        }

        card.Child = root;
        return card;
    }
}
