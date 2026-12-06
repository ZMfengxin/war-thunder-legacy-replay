using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using WTReplay.Core;

namespace WTReplay.Infrastructure;

public static partial class SteamHistoryBuildCatalog
{
    public static IReadOnlyList<HistoricalBuildCandidate> Scan(string steamRoot)
        => ScanDetailed(steamRoot).Candidates;

    public static SteamHistoryBuildScanResult ScanDetailed(string steamRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(steamRoot);
        string logDirectory = Path.Combine(Path.GetFullPath(steamRoot), "logs");
        var records = new List<(string Source, int Line, string Text)>();
        var scannedFiles = new List<string>();
        var warnings = new List<string>();
        foreach (string fileName in new[] { "content_log.previous.txt", "content_log.txt" })
        {
            string path = Path.Combine(logDirectory, fileName);
            if (!File.Exists(path)) continue;
            try
            {
                var info = new FileInfo(path);
                if (info.Length > 64 * 1024 * 1024)
                {
                    warnings.Add($"Steam 更新日志超过 64 MiB，已跳过：{fileName}");
                    continue;
                }

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                int lineNumber = 0;
                while (reader.ReadLine() is string line)
                {
                    lineNumber++;
                    records.Add((fileName, lineNumber, line));
                }
                scannedFiles.Add(fileName);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"{fileName} 无法读取：{error.Message}");
            }
        }
        return new SteamHistoryBuildScanResult(Parse(records), scannedFiles, warnings);
    }

    public static IReadOnlyList<HistoricalBuildCandidate> Parse(
        IEnumerable<(string Source, int Line, string Text)> records)
    {
        var events = new List<BuildUpdate>();
        foreach (var record in records)
        {
            var match = CompletedUpdate().Match(record.Text);
            if (!match.Success || !DateTimeOffset.TryParseExact(match.Groups["date"].Value,
                    "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out DateTimeOffset timestamp)
                || !IsSteamId(match.Groups["build"].Value))
                continue;

            var depots = new Dictionary<uint, string>();
            foreach (Match depot in DepotManifest().Matches(match.Groups["depots"].Value))
            {
                if (uint.TryParse(depot.Groups["depot"].Value, NumberStyles.None,
                        CultureInfo.InvariantCulture, out uint depotId)
                    && depotId is 236394 or 236391
                    && IsSteamId(depot.Groups["manifest"].Value))
                    depots[depotId] = depot.Groups["manifest"].Value;
            }
            if (!depots.ContainsKey(236394) || !depots.ContainsKey(236391)) continue;

            events.Add(new BuildUpdate(timestamp, record.Source, record.Line,
                match.Groups["build"].Value, depots));
        }

        var candidates = new Dictionary<string, HistoricalBuildCandidate>(StringComparer.Ordinal);
        foreach (BuildUpdate update in events.OrderBy(item => item.Timestamp)
                     .ThenBy(item => item.Source, StringComparer.Ordinal).ThenBy(item => item.Line))
        {
            string program = update.Depots[236394];
            string resources = update.Depots[236391];

            string key = string.Join('\u001f', update.BuildId, program, resources);
            if (candidates.ContainsKey(key)) continue;
            candidates.Add(key, new HistoricalBuildCandidate
            {
                BuildId = update.BuildId,
                RecordedOn = DateOnly.FromDateTime(update.Timestamp.LocalDateTime),
                ProgramManifest = program,
                ResourceManifest = resources,
                SourceEvidence = $"{Path.GetFileName(update.Source)}:{update.Line}",
                Status = HistoricalBuildResolutionStatus.Discovered
            });
        }

        return candidates.Values.OrderBy(candidate => candidate.RecordedOn)
            .ThenBy(candidate => ulong.Parse(candidate.BuildId, CultureInfo.InvariantCulture)).ToArray();
    }

    private static bool IsSteamId(string value)
        => value.Length is > 0 and <= 20 && value.All(character => character is >= '0' and <= '9')
            && ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed) && parsed > 0;

    [GeneratedRegex("^\\[(?<date>\\d{4}-\\d{2}-\\d{2} \\d{2}:\\d{2}:\\d{2})\\] AppID 236390 finished update, \\d+ mounted depots \\(BuildID (?<build>\\d+)\\) : (?<depots>.*)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex CompletedUpdate();

    [GeneratedRegex("(?<depot>\\d+) \\((?<manifest>\\d+)\\)", RegexOptions.CultureInvariant)]
    private static partial Regex DepotManifest();

    private sealed record BuildUpdate(DateTimeOffset Timestamp, string Source, int Line,
        string BuildId, IReadOnlyDictionary<uint, string> Depots);
}

public sealed record SteamHistoryBuildScanResult(
    IReadOnlyList<HistoricalBuildCandidate> Candidates,
    IReadOnlyList<string> ScannedFiles,
    IReadOnlyList<string> Warnings);
