#nullable enable
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WTReplay.Core;

public static class HistoricalBuildCatalog
{
    private const int SchemaVersion = 1;
    private const long MaximumFileBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static IReadOnlyList<HistoricalBuildCandidate> Load(string path)
    {
        if (!File.Exists(path)) return [];
        var info = new FileInfo(path);
        if (info.Length is <= 0 or > MaximumFileBytes)
            throw new InvalidDataException("历史 Build 目录缺失或超过 8 MiB。");

        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("schemaVersion", out JsonElement schema)
            || schema.GetInt32() != SchemaVersion
            || !root.TryGetProperty("candidates", out JsonElement candidates)
            || candidates.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("历史 Build 目录格式不受支持。");

        var entries = JsonSerializer.Deserialize<HistoricalBuildCandidate[]>(candidates.GetRawText(), JsonOptions)
            ?? throw new InvalidDataException("历史 Build 目录内容无效。");
        if (entries.Any(candidate => !IsValid(candidate)))
            throw new InvalidDataException("历史 Build 目录包含无效构建记录。");
        return Merge([], entries);
    }

    public static IReadOnlyList<HistoricalBuildCandidate> MergeAndSave(string path,
        IEnumerable<HistoricalBuildCandidate> discovered)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        bool exists = File.Exists(path);
        var previous = Load(path);
        var merged = Merge(previous, discovered);
        if (exists && previous.SequenceEqual(merged)) return merged;

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            new CatalogDocument(SchemaVersion, merged), JsonOptions);
        if (bytes.Length > MaximumFileBytes)
            throw new InvalidDataException("历史 Build 目录超过 8 MiB。");

        string target = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temporary = target + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, target, overwrite: true);
        return merged;
    }

    public static IReadOnlyList<HistoricalBuildCandidate> SelectVerificationCandidates(
        IEnumerable<HistoricalBuildCandidate> candidates, Func<HistoricalBuildCandidate, long> replayDistance)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(replayDistance);

        return candidates.Where(candidate => candidate.Status is
                HistoricalBuildResolutionStatus.Discovered or HistoricalBuildResolutionStatus.RetryableFailure)
            .OrderBy(candidate => candidate.Status == HistoricalBuildResolutionStatus.Discovered ? 0 : 1)
            .ThenBy(replayDistance)
            .ThenBy(candidate => candidate.RecordedOn).ToArray();
    }

    private static IReadOnlyList<HistoricalBuildCandidate> Merge(
        IEnumerable<HistoricalBuildCandidate> previous, IEnumerable<HistoricalBuildCandidate> discovered)
    {
        var merged = new Dictionary<string, HistoricalBuildCandidate>(StringComparer.Ordinal);
        foreach (HistoricalBuildCandidate candidate in previous.Concat(discovered))
        {
            if (!IsValid(candidate))
                throw new InvalidDataException("历史 Build 目录包含无效构建记录。");
            string key = Key(candidate);
            if (!merged.TryGetValue(key, out HistoricalBuildCandidate? existing))
            {
                merged.Add(key, candidate);
                continue;
            }

            if (existing.Status == HistoricalBuildResolutionStatus.Verified
                && candidate.Status != HistoricalBuildResolutionStatus.Verified)
                continue;
            if (candidate.Status != HistoricalBuildResolutionStatus.Discovered
                || existing.Status == HistoricalBuildResolutionStatus.Discovered)
                merged[key] = candidate;
        }
        return merged.Values.OrderBy(candidate => candidate.RecordedOn)
            .ThenBy(candidate => ulong.Parse(candidate.BuildId, CultureInfo.InvariantCulture)).ToArray();
    }

    private static string Key(HistoricalBuildCandidate candidate)
        => string.Join('\u001f', candidate.BuildId, candidate.ProgramManifest, candidate.ResourceManifest);

    private static bool IsValid(HistoricalBuildCandidate? candidate)
        => candidate is not null && IsSteamId(candidate.BuildId) && IsSteamId(candidate.ProgramManifest)
            && IsSteamId(candidate.ResourceManifest) && !string.IsNullOrWhiteSpace(candidate.SourceEvidence)
            && (candidate.GameVersion is null || System.Version.TryParse(candidate.GameVersion, out _))
            && (candidate.Status != HistoricalBuildResolutionStatus.Verified || candidate.GameVersion is not null);

    private static bool IsSteamId(string? value)
        => value is { Length: > 0 and <= 20 } && value.All(character => character is >= '0' and <= '9')
            && ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed) && parsed > 0;

    private sealed record CatalogDocument(int SchemaVersion, IReadOnlyList<HistoricalBuildCandidate> Candidates);
}
