namespace AgentLauncher.Core;

/// <summary>
/// Shortens a path for one display line by replacing middle folders with an ellipsis. The drive or share root and the
/// final folder stay visible. Callers keep the full path for tooltips, automation and every file operation.
/// </summary>
public static class PathDisplay
{
    public const string Ellipsis = "…";

    public static string Fit(string path, Func<string, bool> fits)
    {
        ArgumentNullException.ThrowIfNull(fits);
        if (string.IsNullOrEmpty(path) || fits(path)) return path;
        var separator = path.Contains('\\') ? '\\' : '/';
        var root = Root(path);
        var parts = path[root.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        // A single folder below the root has no middle to elide; the label's own end trimming handles it.
        if (parts.Length < 2) return path;
        string Compose(int head, int tail) =>
            root + string.Join(separator, parts.Take(head).Append(Ellipsis).Concat(parts.Skip(parts.Length - tail)));
        // Keep as many trailing folders as fit, then add leading folders while room remains.
        var tailCount = 1;
        for (var tail = parts.Length - 1; tail > 1; tail--)
        {
            if (!fits(Compose(0, tail))) continue;
            tailCount = tail;
            break;
        }
        var headCount = 0;
        while (headCount + 1 + tailCount < parts.Length && fits(Compose(headCount + 1, tailCount))) headCount++;
        return Compose(headCount, tailCount);
    }

    private static string Root(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        {
            var separators = 0;
            for (var index = 2; index < path.Length; index++)
                if (path[index] is '\\' or '/' && ++separators == 2) return path[..(index + 1)];
            return path;
        }
        if (path.Length >= 2 && path[1] == ':') return path.Length >= 3 && path[2] is '\\' or '/' ? path[..3] : path[..2];
        return path[0] is '\\' or '/' ? path[..1] : "";
    }
}
