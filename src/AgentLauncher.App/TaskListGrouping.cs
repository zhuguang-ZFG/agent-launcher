using AgentLauncher.Core;

namespace AgentLauncher.App;

internal sealed record TaskListBlock(string? CompareGroupId, TaskCard[] Tasks);

internal static class TaskListGrouping
{
    private const string MarkerPrefix = "[对比组 ";
    private const int GroupIdLength = 8;

    public static IReadOnlyList<TaskListBlock> Build(IReadOnlyList<TaskCard> visibleTasks)
    {
        var groups = new Dictionary<string, List<TaskCard>>(StringComparer.Ordinal);
        foreach (var task in visibleTasks)
        {
            if (!TryGetGroupId(task.Note, out var groupId)) continue;
            if (!groups.TryGetValue(groupId, out var members)) groups[groupId] = members = [];
            members.Add(task);
        }

        var grouped = groups.Where(pair => pair.Value.Count >= 2).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var blocks = new List<TaskListBlock>(visibleTasks.Count);
        foreach (var task in visibleTasks)
        {
            if (TryGetGroupId(task.Note, out var groupId) && grouped.TryGetValue(groupId, out var members))
            {
                if (emitted.Add(groupId)) blocks.Add(new(groupId, [.. members]));
            }
            else blocks.Add(new(null, [task]));
        }
        return blocks;
    }

    public static string DisplayNote(string note)
    {
        return TryGetGroupId(note, out _) ? note[(MarkerPrefix.Length + GroupIdLength + 1)..].TrimStart() : note;
    }

    private static bool TryGetGroupId(string note, out string groupId)
    {
        groupId = "";
        var markerEnd = MarkerPrefix.Length + GroupIdLength;
        if (!note.StartsWith(MarkerPrefix, StringComparison.Ordinal) || note.Length <= markerEnd || note[markerEnd] != ']') return false;
        var value = note.AsSpan(MarkerPrefix.Length, GroupIdLength);
        foreach (var character in value)
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f') and not (>= 'A' and <= 'F')) return false;
        groupId = value.ToString().ToLowerInvariant();
        return true;
    }
}
