using System.Text.Json.Serialization;

namespace AgentLauncher.Core;

public enum HubChannelKeyMode { First, Polling, Random }

public sealed record HubChannelRoute([property: JsonRequired] Guid Id, [property: JsonRequired] long Priority,
    [property: JsonRequired] long Weight, [property: JsonRequired] int KeyIndex, [property: JsonRequired] int KeyCount,
    [property: JsonRequired] HubChannelKeyMode KeyMode, [property: JsonRequired] int InitialKeyIndex)
{
    public void Validate()
    {
        if (Id == Guid.Empty || Weight is < 0 or > uint.MaxValue || KeyCount is < 1 or > 1024 || KeyIndex < 0 || KeyIndex >= KeyCount
            || InitialKeyIndex < 0 || InitialKeyIndex >= KeyCount || !Enum.IsDefined(KeyMode)) throw new InvalidDataException("渠道路由身份、权重或密钥序号无效。");
    }
}

public sealed record HubChannelCandidate(Guid UpstreamId, HubChannelRoute Channel);

// Callers supply only authorized, healthy keys. Channel scores are scoped to the caller's authorization/model;
// the key cursor belongs to the channel and advances only among the supplied, permitted keys.
public sealed class HubChannelRouteSelector
{
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly Dictionary<string, Dictionary<Guid, long>> schedules = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, int> cursors = [];

    public Guid Select(string scope, IReadOnlyList<HubChannelCandidate> candidates, bool databaseWeights = false)
    {
        if (string.IsNullOrWhiteSpace(scope) || candidates.Count is < 1 or > 1024 || candidates.Any(item => item.UpstreamId == Guid.Empty)
            || candidates.Select(item => item.UpstreamId).Distinct().Count() != candidates.Count) throw new ArgumentException("无效的渠道候选。");
        foreach (var item in candidates) item.Channel.Validate();
        var tier = candidates.Max(item => item.Channel.Priority);
        var groups = candidates.Where(item => item.Channel.Priority == tier).GroupBy(item => item.Channel.Id).ToArray();
        var positive = databaseWeights || groups.Any(group => group.First().Channel.Weight > 0);
        if (positive && !databaseWeights) groups = groups.Where(group => group.First().Channel.Weight > 0).ToArray();
        serial.Wait();
        try
        {
            if (!schedules.TryGetValue(scope, out var scores))
            {
                if (schedules.Count >= 4096) schedules.Clear();
                scores = []; schedules.Add(scope, scores);
            }
            if (scores.Count != groups.Length || groups.Any(group => !scores.ContainsKey(group.Key))) scores.Clear();
            long total = 0; long highest = long.MinValue; var selected = groups[0];
            foreach (var group in groups)
            {
                var weight = databaseWeights ? group.First().Channel.Weight + 10 : positive ? group.First().Channel.Weight : 1;
                total += weight;
                var score = scores.GetValueOrDefault(group.Key) + weight; scores[group.Key] = score;
                if (score > highest) { highest = score; selected = group; }
            }
            scores[selected.Key] -= total;
            var keys = selected.OrderBy(item => item.Channel.KeyIndex).ToArray();
            var channel = keys[0].Channel;
            if (channel.KeyMode == HubChannelKeyMode.Random) return keys[Random.Shared.Next(keys.Length)].UpstreamId;
            if (channel.KeyMode == HubChannelKeyMode.First) return keys[0].UpstreamId;
            var cursor = cursors.GetValueOrDefault(channel.Id, channel.InitialKeyIndex);
            var key = keys.FirstOrDefault(item => item.Channel.KeyIndex >= cursor) ?? keys[0];
            cursors[channel.Id] = (key.Channel.KeyIndex + 1) % channel.KeyCount;
            return key.UpstreamId;
        }
        finally { serial.Release(); }
    }

    public void Reset()
    {
        serial.Wait();
        try { schedules.Clear(); cursors.Clear(); }
        finally { serial.Release(); }
    }
}
