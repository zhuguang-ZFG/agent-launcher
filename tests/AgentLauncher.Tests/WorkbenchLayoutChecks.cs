using AgentLauncher.Core;

namespace AgentLauncher.Tests;

internal static class WorkbenchLayoutChecks
{
    public static void Run(Action<string, Action> Test)
    {
        void Assert(bool value, string message) { if (!value) throw new Exception(message); }

        Test("workbench grid maps up to 16 panes and rejects overflow", () =>
        {
            Assert(WorkbenchLayout.GridFor(0) == (0, 0), "empty");
            Assert(WorkbenchLayout.GridFor(1) == (1, 1), "1");
            Assert(WorkbenchLayout.GridFor(2) == (2, 1), "2 wide");
            Assert(WorkbenchLayout.GridFor(3) == (2, 2), "3");
            Assert(WorkbenchLayout.GridFor(4) == (2, 2), "4");
            Assert(WorkbenchLayout.GridFor(5) == (2, 3), "5");
            Assert(WorkbenchLayout.GridFor(6) == (2, 3), "6");
            Assert(WorkbenchLayout.GridFor(7) == (2, 4), "7 panes");
            Assert(WorkbenchLayout.GridFor(16) == (2, 8), "16 panes");
            var full=WorkbenchLayout.Layout(1200,800,16);
            Assert(full.Tiles.Count==16 && full.Tiles.Select(tile=>tile.Y).Distinct().Count()==8
                && full.Tiles.All(tile=>tile.Height>=WorkbenchLayout.MinPaneHeight),"full layout overlaps or truncates panes");
            try { WorkbenchLayout.GridFor(17); throw new Exception("17 should throw"); }
            catch (ArgumentOutOfRangeException) { }
            try { WorkbenchLayout.GridFor(-1); throw new Exception("-1 should throw"); }
            catch (ArgumentOutOfRangeException) { }
        });

        Test("narrow width falls back to a scrolling single column", () =>
        {
            Assert(!WorkbenchLayout.UseSingleColumn(420 * 2 + 8, 4), "wide 4");
            Assert(WorkbenchLayout.UseSingleColumn(420 * 2 + 8 - 1, 4), "just too narrow");
            Assert(WorkbenchLayout.UseSingleColumn(2000, 1), "one pane is a single cell");
            Assert(!WorkbenchLayout.UseSingleColumn(2000, 0), "empty is not a column");
            var narrow = WorkbenchLayout.Layout(500, 400, 3);
            Assert(narrow.SingleColumn && narrow.Columns == 1 && narrow.Rows == 3 && narrow.Tiles.Count == 3, "3 stacked");
            Assert(narrow.Tiles.All(t => t.Width == 500 && t.Height >= WorkbenchLayout.MinPaneHeight), "min height and full width");
            Assert(narrow.Tiles[0].Y == 0 && narrow.Tiles[1].Y == narrow.Tiles[0].Height + 8, "stacked with gap");
            Assert(narrow.Tiles[0].Height + 8 + narrow.Tiles[1].Height + 8 + narrow.Tiles[2].Height > 400, "overflows so the host can scroll");
        });

        Test("ACC-L03 three panes fill the workbench with a full-height primary terminal", () =>
        {
            var tiles = WorkbenchLayout.Layout(1000, 800, 3).Tiles;
            Assert(tiles[0] == new WorkbenchTile(0, 0, 0, 496, 800), "primary terminal must fill the left column");
            Assert(tiles[1] == new WorkbenchTile(1, 504, 0, 496, 396), "second terminal at upper right");
            Assert(tiles[2] == new WorkbenchTile(2, 504, 404, 496, 396), "third terminal at lower right");
        });

        Test("PW03 spatial navigation follows rectangle edges, overlap and lateral centers", () =>
        {
            var split = WorkbenchLayout.Layout(1000, 800, 3).Tiles;
            int Move(int from, int dx, int dy) => WorkbenchLayout.NavigateSpatial(split, from, dx, dy);
            Assert(Move(0, 1, 0) == 1 && Move(1, 0, 1) == 2 && Move(2, -1, 0) == 0, "asymmetric neighbors");
            Assert(Move(0, 0, 1) == 0 && Move(2, 1, 0) == 2, "no wrap at an edge");
            var narrow = WorkbenchLayout.Layout(600, 800, 16).Tiles;
            Assert(WorkbenchLayout.NavigateSpatial(narrow, 15, 0, -1) == 14 && WorkbenchLayout.NavigateSpatial(narrow, 8, 1, 0) == 8, "scrolling column");
            WorkbenchTile[] centers = [new(0, 0, 0, 10, 100), new(1, 20, 0, 10, 10), new(2, 20, 45, 10, 10)];
            Assert(WorkbenchLayout.NavigateSpatial(centers, 0, 1, 0) == 2, "closest lateral center among overlapping candidates");
            WorkbenchTile[] overlap = [new(0, 0, 0, 10, 10), new(1, 10, 11, 10, 10), new(2, 3000, 2, 10, 10)];
            Assert(WorkbenchLayout.NavigateSpatial(overlap, 0, 1, 0) == 2, "an overlapping lateral interval outranks every diagonal");
        });

        Test("ACC-L03 wide odd layouts use the full final row", () =>
        {
            var wide = WorkbenchLayout.Layout(1000, 800, 5);
            Assert(!wide.SingleColumn && wide.Columns == 2 && wide.Rows == 3 && wide.Tiles.Count == 5, "2x3");
            Assert(wide.Tiles[0].X == 0 && wide.Tiles[1].X > wide.Tiles[0].X, "row-major");
            Assert(wide.Tiles[4].X == 0 && wide.Tiles[4].Width == 1000, "last terminal uses the empty half-row");
            Assert(wide.Tiles.All(t => t.Width > 0 && t.Height >= WorkbenchLayout.MinPaneHeight), "positive sizes at min height");
        });

        Test("ACC-L03 one to sixteen panes remain reachable without overlapping at responsive boundaries", () =>
        {
            foreach (var width in new double[] { 360, 847, 848, 1280 })
            foreach (var height in new double[] { 400, 800 })
            foreach (var count in Enumerable.Range(1, 16))
            {
                var tiles = WorkbenchLayout.Layout(width, height, count).Tiles;
                Assert(tiles.Count == count && tiles.Select(tile => tile.Index).SequenceEqual(Enumerable.Range(0, count)), "all panes retain their identity");
                foreach (var tile in tiles)
                {
                    Assert(tile.X >= 0 && tile.Y >= 0 && tile.X + tile.Width <= width + 0.01 && tile.Height >= 240, "pane bounds/minimum height");
                    foreach (var other in tiles.Where(other => other.Index > tile.Index))
                        Assert(tile.X + tile.Width <= other.X || other.X + other.Width <= tile.X
                            || tile.Y + tile.Height <= other.Y || other.Y + other.Height <= tile.Y, "terminals overlap");
                }
                var bottom = tiles.Max(tile => tile.Y + tile.Height);
                for (double y = 1; y < bottom; y += 17)
                {
                    var row = tiles.Where(tile => tile.Y <= y && y < tile.Y + tile.Height).OrderBy(tile => tile.X).ToArray();
                    if (row.Length == 0) continue; // Horizontal gap between rows.
                    // Three panes have a short gap halfway down the right column.
                    if (count == 3 && width >= 848 && row.Length == 1 && y >= tiles[1].Height && y < tiles[2].Y) continue;
                    Assert(row[0].X == 0 && Math.Abs(row[^1].X + row[^1].Width - width) < 0.01, "unused half-row");
                }
            }
        });

        Test("wide layout never shrinks tiles below the minimum height", () =>
        {
            var tight = WorkbenchLayout.Layout(848, 400, 6);
            Assert(!tight.SingleColumn && tight.Columns == 2 && tight.Rows == 3 && tight.Tiles.Count == 6, "2x3 at 848x400");
            Assert(tight.Tiles.All(t => t.Height >= WorkbenchLayout.MinPaneHeight && t.Width >= WorkbenchLayout.MinPaneWidth), "min size");
            Assert(tight.Tiles[0].Y == 0 && tight.Tiles[2].Y == tight.Tiles[0].Height + WorkbenchLayout.DefaultGap, "row gap");
            Assert(tight.Tiles.Max(t => t.Y + t.Height) > 400, "overflows so the host can scroll");
        });

        Test("two panes are side by side when wide and stacked when narrow", () =>
        {
            var side = WorkbenchLayout.Layout(1200, 600, 2);
            Assert(!side.SingleColumn && side.Tiles.Count == 2 && side.Tiles[0].Y == side.Tiles[1].Y, "side by side");
            var stacked = WorkbenchLayout.Layout(500, 800, 2);
            Assert(stacked.SingleColumn && stacked.Tiles[0].X == stacked.Tiles[1].X && stacked.Tiles[1].Y > stacked.Tiles[0].Y, "stacked");
        });

        Test("zero panes layout is empty and window mode stays on the workbench after exits", () =>
        {
            var empty = WorkbenchLayout.Layout(800, 600, 0);
            Assert(empty.Tiles.Count == 0 && empty.Columns == 0 && empty.Rows == 0 && !empty.SingleColumn, "empty result");
            Assert(WorkbenchLayout.AfterLaunchAttempt(0) == MainWindowMode.StartPage, "launch none");
            Assert(WorkbenchLayout.AfterLaunchAttempt(1) == MainWindowMode.Workbench, "launch one");
            Assert(WorkbenchLayout.AfterAllPanesExited() == MainWindowMode.Workbench, "stay");
            Assert(WorkbenchLayout.ShowBackToStart(MainWindowMode.Workbench, 0), "offer return");
            Assert(!WorkbenchLayout.ShowBackToStart(MainWindowMode.Workbench, 2), "still running");
            Assert(!WorkbenchLayout.ShowBackToStart(MainWindowMode.StartPage, 0), "already there");
        });
    }
}
