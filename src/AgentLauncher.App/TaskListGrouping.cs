using AgentLauncher.Core;

namespace AgentLauncher.App;

internal static class TaskListGrouping
{
    private const string MarkerPrefix = "[对比组 ";
    private const int GroupIdLength = 8;

    // Compare groups are retired; notes saved by the old feature keep only a valid marker out of the card text.
    public static string DisplayNote(string note)
    {
        var markerEnd = MarkerPrefix.Length + GroupIdLength;
        if (!note.StartsWith(MarkerPrefix, StringComparison.Ordinal) || note.Length <= markerEnd || note[markerEnd] != ']') return note;
        foreach (var character in note.AsSpan(MarkerPrefix.Length, GroupIdLength))
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f') and not (>= 'A' and <= 'F')) return note;
        return note[(markerEnd + 1)..].TrimStart();
    }
}
