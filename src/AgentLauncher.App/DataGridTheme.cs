using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace AgentLauncher.App;

internal static class DataGridTheme
{
    internal static void Apply(DataGrid grid)
    {
        grid.SetResourceReference(Control.BackgroundProperty, "Surface"); grid.SetResourceReference(Control.ForegroundProperty, "Ink");
        grid.SetResourceReference(Control.BorderBrushProperty, "Line"); grid.SetResourceReference(DataGrid.HorizontalGridLinesBrushProperty, "Line");
        grid.SetResourceReference(DataGrid.VerticalGridLinesBrushProperty, "Line"); grid.SetResourceReference(DataGrid.RowBackgroundProperty, "Surface");
        grid.SetResourceReference(DataGrid.AlternatingRowBackgroundProperty, "Surface"); grid.BorderThickness = new(1); grid.GridLinesVisibility = DataGridGridLinesVisibility.Horizontal;
        grid.HeadersVisibility = DataGridHeadersVisibility.Column; grid.RowHeight = 34;
        var header = new Style(typeof(DataGridColumnHeader));
        header.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("HeaderSurface")));
        header.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("Muted")));
        header.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension("Line")));
        header.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0, 0, 0, 1)));
        header.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 6, 8, 6)));
        grid.ColumnHeaderStyle = header;
        var row = new Style(typeof(DataGridRow));
        row.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("Surface")));
        row.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("Ink")));
        var selectedRow = new Trigger { Property = DataGridRow.IsSelectedProperty, Value = true };
        selectedRow.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("Selected")));
        selectedRow.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("SelectionInk"))); row.Triggers.Add(selectedRow); grid.RowStyle = row;
        var cell = new Style(typeof(DataGridCell));
        cell.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("Surface")));
        cell.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("Ink")));
        cell.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        cell.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 4, 8, 4)));
        var selectedCell = new Trigger { Property = DataGridCell.IsSelectedProperty, Value = true };
        selectedCell.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("Selected")));
        selectedCell.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("SelectionInk"))); cell.Triggers.Add(selectedCell);
        var focusedCell = new Trigger { Property = UIElement.IsKeyboardFocusWithinProperty, Value = true };
        focusedCell.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        focusedCell.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension("Accent"))); cell.Triggers.Add(focusedCell); grid.CellStyle = cell;
    }
}
