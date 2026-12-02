namespace AgentLauncher.Core;

public enum MainWindowMode
{
    StartPage,
    Workbench
}

public enum WorkbenchPaneStatus
{
    Starting,
    Running,
    Waiting,
    Pressure,
    Exited
}

public readonly record struct WorkbenchTile(int Index, double X, double Y, double Width, double Height);

public sealed record WorkbenchLayoutResult(int Columns, int Rows, bool SingleColumn, IReadOnlyList<WorkbenchTile> Tiles);

public static class WorkbenchLayout
{
    public const int MaxPanes = ResourcePolicy.MaxConcurrentAgents;
    public const int MinPaneWidth = 420;
    public const int MinPaneHeight = 240;
    public const double DefaultGap = 8;

    public static (int Columns, int Rows) GridFor(int paneCount)
    {
        if (paneCount is < 0 or > MaxPanes) throw new ArgumentOutOfRangeException(nameof(paneCount));
        return paneCount switch
        {
            0 => (0, 0),
            1 => (1, 1),
            2 => (2, 1),
            <= 4 => (2, 2),
            _ => (2, (paneCount + 1) / 2)
        };
    }

    public static bool UseSingleColumn(double width, int paneCount, double gap = DefaultGap)
    {
        if (paneCount <= 0) return false;
        if (paneCount == 1) return true;
        return width < MinPaneWidth * 2 + gap;
    }

    public static WorkbenchLayoutResult Layout(double width, double height, int paneCount, double gap = DefaultGap)
    {
        if (paneCount is < 0 or > MaxPanes) throw new ArgumentOutOfRangeException(nameof(paneCount));
        if (paneCount == 0) return new WorkbenchLayoutResult(0, 0, false, Array.Empty<WorkbenchTile>());
        var single = UseSingleColumn(width, paneCount, gap);
        if (single)
        {
            var available = height - gap * (paneCount - 1);
            var even = available / paneCount;
            var tileHeight = even < MinPaneHeight ? MinPaneHeight : even;
            var tiles = new WorkbenchTile[paneCount];
            for (var i = 0; i < paneCount; i++)
                tiles[i] = new WorkbenchTile(i, 0, i * (tileHeight + gap), width, tileHeight);
            return new WorkbenchLayoutResult(1, paneCount, true, tiles);
        }

        var (columns, rows) = GridFor(paneCount);
        var tileWidth = (width - gap * (columns - 1)) / columns;
        var evenWide = (height - gap * (rows - 1)) / rows;
        var tileHeightWide = evenWide < MinPaneHeight ? MinPaneHeight : evenWide;
        if (paneCount == 3)
        {
            return new WorkbenchLayoutResult(columns, rows, false,
            [
                new(0, 0, 0, tileWidth, tileHeightWide * 2 + gap),
                new(1, tileWidth + gap, 0, tileWidth, tileHeightWide),
                new(2, tileWidth + gap, tileHeightWide + gap, tileWidth, tileHeightWide)
            ]);
        }
        var tilesWide = new List<WorkbenchTile>(paneCount);
        for (var i = 0; i < paneCount; i++)
        {
            var row = i / columns;
            var column = i % columns;
            var lastFullRow = paneCount % 2 == 1 && i == paneCount - 1;
            tilesWide.Add(new WorkbenchTile(i, column * (tileWidth + gap), row * (tileHeightWide + gap), lastFullRow ? width : tileWidth, tileHeightWide));
        }
        return new WorkbenchLayoutResult(columns, rows, false, tilesWide);
    }

    public static MainWindowMode AfterLaunchAttempt(int startedCount) =>
        startedCount >= 1 ? MainWindowMode.Workbench : MainWindowMode.StartPage;

    public static MainWindowMode AfterAllPanesExited() => MainWindowMode.Workbench;

    public static bool ShowBackToStart(MainWindowMode mode, int runningOrStartingCount) =>
        mode == MainWindowMode.Workbench && runningOrStartingCount == 0;

    public static int NavigateSpatial(IReadOnlyList<WorkbenchTile> tiles, int currentIndex, int dx, int dy)
    {
        if (tiles is null || tiles.Count <= 1 || (uint)currentIndex >= (uint)tiles.Count || (dx == 0) == (dy == 0))
            return Math.Clamp(currentIndex, 0, Math.Max(0, (tiles?.Count ?? 1) - 1));

        var horizontal = dx != 0;
        var forward = (horizontal ? dx : dy) > 0;
        (double Start, double End, double SideStart, double SideEnd) Bounds(WorkbenchTile tile) => horizontal
            ? (tile.X, tile.X + tile.Width, tile.Y, tile.Y + tile.Height)
            : (tile.Y, tile.Y + tile.Height, tile.X, tile.X + tile.Width);
        var current = Bounds(tiles[currentIndex]);
        var bestIndex = currentIndex;
        var bestOverlaps = false;
        var bestScore = double.MaxValue;
        for (var i = 0; i < tiles.Count; i++)
        {
            if (i == currentIndex) continue;
            var candidate = Bounds(tiles[i]);
            var gap = forward ? candidate.Start - current.End : current.Start - candidate.End;
            if (gap < -0.000001) continue;
            var overlaps = candidate.SideStart < current.SideEnd && current.SideStart < candidate.SideEnd;
            var centerOffset = Math.Abs((candidate.SideStart + candidate.SideEnd - current.SideStart - current.SideEnd) / 2);
            var score = Math.Max(0, gap) + centerOffset;
            if (overlaps && !bestOverlaps || overlaps == bestOverlaps && score < bestScore - 0.000001)
            {
                bestIndex = i;
                bestOverlaps = overlaps;
                bestScore = score;
            }
        }
        return bestIndex;
    }
}
