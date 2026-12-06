#nullable enable
namespace WTReplay.Core;

internal sealed record BuildOption(BuildSpec Build, CompatibilityEvidence Evidence)
{
    public string Key => KeyFor(Build);

    public static string KeyFor(BuildSpec build)
        => $"{build.Id}/{build.ProgramManifest}/{build.ResourceManifest}/{build.Profile}";
}

internal sealed record DownloadChoices(string ReplayId, IReadOnlyList<BuildOption> Options);

internal sealed record DownloadSelection(IReadOnlyList<BuildSpec> Builds, bool IsExact);

internal static class DownloadPlanner
{
    private const int ExactSearchCandidateLimit = 24;
    private const int ExactSearchStateLimit = 50_000;

    public static DownloadSelection Select(IReadOnlyList<DownloadChoices> choices, CancellationToken ct)
    {
        var candidates = choices.SelectMany(replay => replay.Options).GroupBy(option => option.Key)
            .Select(group => group.First().Build).OrderBy(BuildOption.KeyFor, StringComparer.Ordinal).ToArray();
        var candidateIndexes = candidates.Select((candidate, position) => (Key: BuildOption.KeyFor(candidate), position))
            .ToDictionary(pair => pair.Key, pair => pair.position, StringComparer.Ordinal);
        int[][] options = choices.Select(replay => replay.Options.Select(option => candidateIndexes[option.Key])
            .Distinct().ToArray()).ToArray();
        int[][] coverage = candidates.Select((_, candidate) => Enumerable.Range(0, options.Length)
            .Where(replay => options[replay].Contains(candidate)).ToArray()).ToArray();
        HashSet<int> forced = options.Where(alternatives => alternatives.Length == 1)
            .Select(alternatives => alternatives[0]).ToHashSet();
        var best = StartWithGreedy();
        bool proven = best.Count == forced.Count;
        int remainingCandidates = options.Where(alts => !alts.Any(forced.Contains))
            .SelectMany(alts => alts).Distinct().Count();
        if (!proven && remainingCandidates <= ExactSearchCandidateLimit)
        {
            var chosen = new HashSet<int>(forced);
            int visited = 0;
            bool limitReached = false;
            Search();
            proven = !limitReached;

            void Search()
            {
                ct.ThrowIfCancellationRequested();
                if (++visited > ExactSearchStateLimit)
                {
                    limitReached = true;
                    return;
                }

                int[]? uncovered = options.Where(alternatives => !alternatives.Any(chosen.Contains))
                    .MinBy(alternatives => alternatives.Length);
                if (uncovered is null)
                {
                    if (IsPreferred(chosen, best))
                        best = new HashSet<int>(chosen);
                    return;
                }
                if (chosen.Count >= best.Count)
                    return;

                foreach (int candidate in uncovered)
                {
                    chosen.Add(candidate);
                    Search();
                    chosen.Remove(candidate);
                    if (limitReached)
                        return;
                }
            }
        }

        return new DownloadSelection(best.Order().Select(candidate => candidates[candidate]).ToArray(), proven);

        HashSet<int> StartWithGreedy()
        {
            var selected = new HashSet<int>(forced);
            var uncovered = Enumerable.Range(0, options.Length)
                .Where(replay => !options[replay].Any(selected.Contains)).ToHashSet();
            while (uncovered.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                int next = Enumerable.Range(0, candidates.Length).Where(candidate => !selected.Contains(candidate))
                    .OrderByDescending(candidate => coverage[candidate].Count(uncovered.Contains))
                    .ThenBy(candidate => candidates[candidate].EstimatedDownloadGiB ?? double.PositiveInfinity)
                    .ThenBy(candidate => candidates[candidate].EstimatedDiskGiB ?? double.PositiveInfinity)
                    .First();
                selected.Add(next);
                uncovered.ExceptWith(coverage[next]);
            }

            foreach (int candidate in selected.Where(candidate => !forced.Contains(candidate)).OrderDescending().ToArray())
            {
                if (coverage[candidate].All(replay => options[replay].Any(other => other != candidate && selected.Contains(other))))
                    selected.Remove(candidate);
            }
            return selected;
        }

        bool IsPreferred(HashSet<int> current, HashSet<int> previous)
        {
            if (current.Count != previous.Count)
                return current.Count < previous.Count;
            double currentTraffic = current.Sum(candidate => candidates[candidate].EstimatedDownloadGiB ?? double.PositiveInfinity);
            double previousTraffic = previous.Sum(candidate => candidates[candidate].EstimatedDownloadGiB ?? double.PositiveInfinity);
            if (currentTraffic != previousTraffic)
                return currentTraffic < previousTraffic;
            double currentDisk = current.Sum(candidate => candidates[candidate].EstimatedDiskGiB ?? double.PositiveInfinity);
            double previousDisk = previous.Sum(candidate => candidates[candidate].EstimatedDiskGiB ?? double.PositiveInfinity);
            if (currentDisk != previousDisk)
                return currentDisk < previousDisk;
            // Manifest order makes equal-cost plans stable.
            int firstDifferent = Enumerable.Range(0, candidates.Length)
                .FirstOrDefault(candidate => current.Contains(candidate) != previous.Contains(candidate), -1);
            return firstDifferent >= 0 && current.Contains(firstDifferent);
        }
    }
}
