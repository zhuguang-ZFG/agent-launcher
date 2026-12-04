namespace AgentLauncher.Core;

// Smooth weighted round-robin. Callers pass only healthy, authorized candidates.
public sealed class HubWeightedRouteSelector
{
    private readonly object sync = new();
    private readonly Dictionary<string, Dictionary<Guid, long>> schedules = new(StringComparer.Ordinal);
    public Guid Select(string scope, IReadOnlyList<(Guid Id, int Weight)> candidates)
    {
        if (string.IsNullOrWhiteSpace(scope) || candidates.Count is < 1 or > 1024 || candidates.Any(item => item.Id == Guid.Empty || item.Weight is < 1 or > 1000)
            || candidates.Select(item => item.Id).Distinct().Count() != candidates.Count) throw new ArgumentException("无效的加权路由候选。");
        lock (sync)
        {
            if (!schedules.TryGetValue(scope, out var scores))
            {
                if (schedules.Count >= 4096) schedules.Clear();
                scores = []; schedules.Add(scope, scores);
            }
            if (scores.Count != candidates.Count || candidates.Any(item => !scores.ContainsKey(item.Id))) scores.Clear();
            var total = candidates.Sum(item => item.Weight); Guid selected = default; long highest = long.MinValue;
            foreach (var candidate in candidates)
            {
                var score = scores.GetValueOrDefault(candidate.Id) + candidate.Weight; scores[candidate.Id] = score;
                if (score > highest) { highest = score; selected = candidate.Id; }
            }
            scores[selected] -= total; return selected;
        }
    }

    public void Reset()
    {
        lock (sync) schedules.Clear();
    }
}
