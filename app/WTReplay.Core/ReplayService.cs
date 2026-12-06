#nullable enable
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text.Json;

namespace WTReplay.Core;

public sealed class ReplayService
{
    private const int InstallMarkerSizeLimit = 16 * 1024;
    private const string InstallMarkerFileName = ".wtreplay-install.json";
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private readonly VersionIndex index;
    private readonly IReadOnlyList<HistoricalBuildCandidate> historicalBuilds;
    private readonly ConcurrentDictionary<string, CachedAlternate> alternateCache = new(PathComparer);
    private readonly ConcurrentDictionary<string, CachedClientDigest> clientDigestCache = new(PathComparer);

    public ReplayService(string versionIndexPath, string? historicalBuildCatalogPath = null)
    {
        index = VersionIndex.Load(versionIndexPath);
        historicalBuilds = historicalBuildCatalogPath is null
            ? [] : HistoricalBuildCatalog.Load(historicalBuildCatalogPath);
    }

    public VersionIndexStats IndexStats => new(index.BuildCount, index.AlternateCount, index.RangeCount);

    public IReadOnlyList<HistoricalBuildCandidate> HistoricalBuilds => historicalBuilds;

    public IReadOnlyList<BuildSpec> GetBuildsForVersion(string version)
        => index.FindAll(version).Select(Build)
            .Concat(historicalBuilds.Where(candidate => candidate.GameVersion == version
                    && candidate.Status == HistoricalBuildResolutionStatus.Verified)
                .Select(Build))
            .DistinctBy(build => string.Join('\u001f', build.Id, build.ProgramManifest, build.ResourceManifest))
            .ToArray();

    public IReadOnlyList<BuildSpec> GetAvailableBuilds() => index.Builds.Select(Build)
        .Concat(historicalBuilds.Where(candidate => candidate.GameVersion is not null
                && candidate.Status == HistoricalBuildResolutionStatus.Verified)
            .Select(Build))
        .DistinctBy(build => string.Join('\u001f', build.Id, build.ProgramManifest, build.ResourceManifest))
        .OrderByDescending(build => build.SteamRecordedOn)
        .ThenByDescending(build => Version.Parse(build.GameVersion))
        .ThenBy(build => build.Id, StringComparer.Ordinal).ToArray();

    public DateOnly? GetClientRecordedOn(InstalledClient client)
    {
        if (client.Version is null) return null;
        if (client.BuildId is string id)
        {
            var build = index.FindBuild(id);
            return build?.GameVersion == client.Version ? RecordedOn(build) : null;
        }
        var candidates = index.FindAll(client.Version);
        return candidates.Count == 1 ? RecordedOn(candidates[0]) : null;
    }

    public async Task<IReadOnlyList<ReplayEntry>> ImportAsync(
        IEnumerable<string> paths, CancellationToken ct = default)
        => (await ImportWithDetailsAsync(paths, ct).ConfigureAwait(false)).Entries;

    public Task<ReplayImportResult> ImportWithDetailsAsync(
        IEnumerable<string> paths, CancellationToken ct = default)
    {
        var input = paths.ToArray();
        return Task.Run(() => Import(input, ct), ct);
    }

    public Task<IReadOnlyList<InstalledClient>> DiscoverClientsAsync(string? managedRoot,
        IEnumerable<string>? registeredPaths = null, CancellationToken ct = default) =>
        DiscoverClientsInRootsAsync(string.IsNullOrWhiteSpace(managedRoot) ? [] : [managedRoot], registeredPaths, ct);

    public Task<IReadOnlyList<InstalledClient>> DiscoverClientsInRootsAsync(IEnumerable<string> managedRoots,
        IEnumerable<string>? registeredPaths = null, CancellationToken ct = default)
    {
        var roots = managedRoots.ToArray();
        var registered = registeredPaths?.ToArray() ?? [];
        return Task.Run<IReadOnlyList<InstalledClient>>(() =>
        {
            var inspected = new HashSet<string>(PathComparer);
            var scanned = new HashSet<string>(PathComparer);
            var candidates = new List<InstalledClient>();
            foreach (string path in registered)
                InspectIfAvailable(path);

            foreach (string root in roots)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string normalized = ClientCatalog.NormalizeDirectory(root);
                    if (!scanned.Add(normalized)) continue;
                    InspectIfAvailable(normalized);
                    foreach (string directory in ClientCatalog.DiscoverDirectories(normalized))
                        InspectIfAvailable(directory);
                }
                catch (Exception error) when (IsFileError(error))
                {
                    // An unavailable managed directory must not hide explicitly registered copies.
                }
            }

            return candidates.OrderBy(client => client.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(client => client.Path, PathComparer).ToArray();

            void InspectIfAvailable(string path)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string normalized = ClientCatalog.NormalizeDirectory(path);
                    if (inspected.Add(normalized)) candidates.Add(InspectClient(normalized));
                }
                catch (Exception error) when (IsFileError(error))
                {
                    // A stale registration can be presented by the caller separately.
                }
            }
        }, ct);
    }

    public InstalledClient InspectClient(string directoryPath)
        => Installed(ClientCatalog.Inspect(directoryPath));

    public static BuildInstallIdentity CreateInstallIdentity(string directoryPath, BuildSpec build)
    {
        var client = ClientCatalog.Inspect(directoryPath);
        bool profileMismatch = build.GameVersion == "2.57.1.126" && client.ResourceProfile != build.Profile;
        if (!client.HasCoreResources || client.GameVersion != build.GameVersion
            || build.Profile != ClientCatalog.FullProfile || profileMismatch)
            throw new InvalidDataException("安装的客户端与经核验的 Steam 构建不符。");

        var executable = ReadStamp(client.ExecutablePath);
        string manifestPath = Path.Combine(client.DirectoryPath, "warthunder.yup");
        var manifest = ReadStamp(manifestPath);
        using var executableStream = File.OpenRead(client.ExecutablePath);
        using var manifestStream = File.OpenRead(manifestPath);
        var identity = new BuildInstallIdentity(build.Id, build.GameVersion, build.ProgramManifest,
            build.ResourceManifest, build.Profile, VersionIndex.ComputeSha256(executableStream),
            VersionIndex.ComputeSha256(manifestStream));
        if (executable != ReadStamp(client.ExecutablePath) || manifest != ReadStamp(manifestPath))
            throw new IOException("核验期间客户端文件发生变化。");
        return identity;
    }

    public Task<PreparationPlan> PlanAsync(IEnumerable<ReplayEntry> replays,
        IEnumerable<InstalledClient> clients, CancellationToken ct = default)
        => PlanAsync(replays, clients, [], ct);

    public Task<PreparationPlan> PlanAsync(IEnumerable<ReplayEntry> replays,
        IEnumerable<InstalledClient> clients, IEnumerable<BuildSpec> pendingBuilds, CancellationToken ct = default)
    {
        var replaySnapshot = replays.ToArray();
        var clientSnapshot = clients.ToArray();
        var pendingSnapshot = pendingBuilds.Select(BuildOption.KeyFor).ToHashSet(StringComparer.Ordinal);
        return Task.Run(() => Plan(replaySnapshot, clientSnapshot, pendingSnapshot, ct), ct);
    }

    public ProcessStartInfo CreateStartInfo(ReplayEntry replay, InstalledClient client)
        => CreateStartInfo(replay, client, manualSelection: false);

    public ProcessStartInfo CreateManualStartInfo(ReplayEntry replay, InstalledClient client)
        => CreateStartInfo(replay, client, manualSelection: true);

    private ProcessStartInfo CreateStartInfo(ReplayEntry replay, InstalledClient client, bool manualSelection)
    {
        // Recheck the files immediately before passing control to a launcher.
        var currentReplay = ReadEntry(replay.Path);
        if (currentReplay.State == ReplayState.Invalid)
            throw new InvalidDataException(currentReplay.Error);
        if (currentReplay.Version != replay.Version || currentReplay.Protocol != replay.Protocol
            || currentReplay.Map != replay.Map || currentReplay.Mission != replay.Mission
            || (replay.FileSize.HasValue && replay.FileSize != currentReplay.FileSize)
            || (replay.LastWriteTimeUtc.HasValue && replay.LastWriteTimeUtc != currentReplay.LastWriteTimeUtc))
            throw new IOException("录像已经变化，请重新读取后再播放。");

        var inspected = InspectClient(client.Path);
        var currentClient = LegacyClient(inspected);
        if (inspected.Version != client.Version
            || !PathComparer.Equals(inspected.ExecutablePath, client.ExecutablePath)
            || inspected.Profile != client.Profile
            || inspected.BuildId != client.BuildId
            || (client.ExecutableStamp.HasValue && client.ExecutableStamp != inspected.ExecutableStamp)
            || (client.ManifestStamp.HasValue && client.ManifestStamp != inspected.ManifestStamp))
            throw new IOException("客户端已经变化，请刷新客户端列表后再播放。");

        if (!client.HasCoreResources)
            throw new IOException(client.MissingCoreResource ?? "客户端资源需要修复。");
        var missing = currentClient.GetMissingReplayResource(currentReplay.Map);
        if (missing is not null)
            throw new IOException($"客户端缺少播放资源 {missing}。");
        if (!manualSelection && (currentReplay.Version is null || currentReplay.Version != currentClient.GameVersion))
        {
            var rules = FindRules(currentReplay, index.FindVerifiedAlternates(currentReplay.Version, currentReplay.Path));
            if (!rules.Any(rule => rule.AppliesTo(currentClient.GameVersion, currentClient.ResourceProfile)
                && InstalledBuildProof.Matches(currentClient, rule.ExecutableSha256, rule.ManifestSha256)))
                throw new InvalidOperationException("找不到这份录像与所选客户端的兼容记录。");
        }

        return ClientCatalog.CreateStartInfo(currentClient, currentReplay.Path);
    }

    private static ReplayImportResult Import(string[] paths, CancellationToken ct)
    {
        List<ReplayEntry> entries = [];
        List<ImportIssue> issues = [];
        HashSet<string> seenFiles = new(PathComparer);
        HashSet<string> seenFolders = new(PathComparer);
        int duplicates = 0;

        foreach (string input in paths)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
                if (Directory.Exists(path))
                    ScanFolder(path);
                else if (IsReplayPath(path))
                    AddReplay(path);
                else
                    issues.Add(new ImportIssue(path, "请选择录像文件或包含录像的文件夹。"));
            }
            catch (Exception error) when (IsFileError(error))
            {
                issues.Add(new ImportIssue(input, FileErrorMessage(error)));
            }
        }

        return new ReplayImportResult(entries.AsReadOnly(), duplicates, issues.AsReadOnly());

        void AddReplay(string path)
        {
            if (seenFiles.Add(path))
                entries.Add(ReadEntry(path));
            else
                duplicates++;
        }

        void ScanFolder(string root)
        {
            Stack<string> remaining = new();
            remaining.Push(root);
            while (remaining.TryPop(out string? folder))
            {
                ct.ThrowIfCancellationRequested();
                if (!seenFolders.Add(folder))
                    continue;
                try
                {
                    foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                    {
                        ct.ThrowIfCancellationRequested();
                        if ((entry.Attributes & FileAttributes.Directory) != 0)
                        {
                            if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
                                remaining.Push(entry.FullName);
                        }
                        else if (IsReplayPath(entry.Name))
                        {
                            AddReplay(entry.FullName);
                        }
                    }
                }
                catch (Exception error) when (IsFileError(error))
                {
                    issues.Add(new ImportIssue(folder, FileErrorMessage(error)));
                }
            }
        }
    }

    private static bool IsReplayPath(string path)
        => string.Equals(Path.GetExtension(path), ".wrpl", StringComparison.OrdinalIgnoreCase);

    private static ReplayEntry ReadEntry(string path)
    {
        var item = new ReplayEntry { Id = IdForPath(path), Path = path, Name = Path.GetFileName(path) };
        try
        {
            var stamp = ReadStamp(path);
            var info = ReplayReader.Read(path);
            if (stamp != ReadStamp(path))
                throw new IOException("录像正在变化，稍后重新读取。");
            return item with
            {
                Version = info.GameVersion,
                Map = info.Map,
                Mission = info.Mission,
                Date = info.Date,
                Protocol = info.Protocol,
                State = info.GameVersion is null ? ReplayState.UnknownVersion : ReplayState.Recognized,
                FileSize = stamp.Length,
                LastWriteTimeUtc = stamp.LastWriteTimeUtc,
                CreatedTimeUtc = stamp.CreatedTimeUtc
            };
        }
        catch (Exception error) when (IsFileError(error))
        {
            return item with { State = ReplayState.Invalid, Error = FileErrorMessage(error) };
        }
    }

    public static ReplayEntry Refresh(ReplayEntry replay)
    {
        try
        {
            var stamp = ReadStamp(replay.Path);
            if (replay.State != ReplayState.Invalid && stamp.Length == replay.FileSize && stamp.LastWriteTimeUtc == replay.LastWriteTimeUtc
                && stamp.CreatedTimeUtc == replay.CreatedTimeUtc)
            {
                var state = replay.Version is null ? ReplayState.UnknownVersion : ReplayState.Recognized;
                return replay.State == state && replay.Error is null && replay.MatchedClientId is null
                    ? replay : replay with { State = state, Error = null, MatchedClientId = null };
            }
            var current = ReadEntry(replay.Path);
            return current with { Id = replay.Id };
        }
        catch (Exception error) when (IsFileError(error))
        {
            return replay with { State = ReplayState.Invalid, Error = FileErrorMessage(error) };
        }
    }

    private PreparationPlan Plan(ReplayEntry[] replays, InstalledClient[] clients,
        HashSet<string> pendingBuildKeys, CancellationToken ct)
    {
        var seen = new HashSet<string>(PathComparer);
        List<ReplayEntry> refreshed = [];
        List<ReplayAssignment> assignments = [];
        List<ReplayEntry> unresolved = [];
        List<DownloadChoices> downloads = [];
        var reusedBuilds = new Dictionary<string, BuildSpec>(StringComparer.Ordinal);
        int pendingReplayCount = 0;
        var available = clients.Where(client => client.HasCoreResources)
            .OrderByDescending(client => client.Profile == ClientCatalog.FullProfile)
            .ThenBy(client => client.Path, PathComparer).ToArray();
        foreach (var existing in replays)
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(existing.Path))
                continue;
            var replay = Refresh(existing);
            refreshed.Add(replay);
            if (replay.State == ReplayState.Invalid)
            {
                unresolved.Add(replay with { MatchedClientId = null });
                continue;
            }
            if (replay.Version is null)
            {
                unresolved.Add(replay with
                {
                    State = ReplayState.UnknownVersion,
                    MatchedClientId = null,
                    Error = "录像头中没有读到受支持的录制版本。"
                });
                continue;
            }

            var local = available.FirstOrDefault(client => client.Version == replay.Version && ContainsMap(client, replay.Map));
            if (local is not null)
            {
                AddLocal(local, CompatibilityEvidence.ExactVersion);
                continue;
            }

            CompatibilityRule[] rules;
            try
            {
                rules = FindRules(replay, GetAlternates(replay)).ToArray();
            }
            catch (Exception error) when (IsFileError(error))
            {
                unresolved.Add(replay with { State = ReplayState.Invalid, Error = FileErrorMessage(error), MatchedClientId = null });
                continue;
            }

            if (rules.Length > 0)
            {
                var match = (from candidate in available
                    from rule in rules
                    where rule.AppliesTo(candidate.Version, candidate.Profile)
                        && ContainsMap(candidate, replay.Map) && MatchesProof(candidate, rule)
                    orderby rule.Evidence
                    select (Client: candidate, Rule: rule)).FirstOrDefault();
                if (match.Client is not null)
                {
                    AddLocal(match.Client, match.Rule.Evidence, match.Rule.Build.Id);
                    continue;
                }
            }

            var options = GetBuildsForVersion(replay.Version)
                .Select(build => new BuildOption(build, CompatibilityEvidence.ExactVersion)).ToList();
            options.AddRange(rules.Select(rule => new BuildOption(rule.Build, rule.Evidence)));

            if (options.Count > 0)
            {
                var pending = options.Where(option => pendingBuildKeys.Contains(option.Key))
                    .OrderBy(option => option.Evidence).ThenBy(option => option.Key, StringComparer.Ordinal).FirstOrDefault();
                if (pending is null)
                {
                    downloads.Add(new DownloadChoices(replay.Id, options));
                }
                else
                {
                    reusedBuilds.TryAdd(pending.Key, pending.Build);
                    pendingReplayCount++;
                    assignments.Add(new ReplayAssignment
                    {
                        ReplayId = replay.Id, BuildId = pending.Build.Id, Evidence = pending.Evidence,
                        HasPendingDownload = true
                    });
                }
                continue;
            }

            bool missingMap = available.Any(client => client.Version == replay.Version);
            bool incomplete = clients.Any(client => client.Version == replay.Version && !client.HasCoreResources);
            unresolved.Add(replay with
            {
                State = ReplayState.Unresolved,
                MatchedClientId = null,
                Error = missingMap ? "同版本客户端缺少这场录像的地图资源。"
                    : incomplete ? "同版本客户端缺少基本游戏文件。"
                    : ReplayCatalogGap(replay.Version)
            });

            void AddLocal(InstalledClient client, CompatibilityEvidence evidence, string? buildId = null)
            {
                assignments.Add(new ReplayAssignment
                {
                    ReplayId = replay.Id, ClientId = client.Id, BuildId = buildId ?? client.BuildId, Evidence = evidence
                });
            }
        }

        int readyCount = assignments.Count - pendingReplayCount;
        var selection = DownloadPlanner.Select(downloads, ct);
        var selectedBuilds = selection.Builds.ToDictionary(BuildOption.KeyFor);
        foreach (var choices in downloads)
        {
            var selected = choices.Options.Where(option => selectedBuilds.ContainsKey(option.Key))
                .OrderBy(option => option.Evidence).ThenBy(option => option.Key, StringComparer.Ordinal).First();
            assignments.Add(new ReplayAssignment
            {
                ReplayId = choices.ReplayId, BuildId = selected.Build.Id, Evidence = selected.Evidence
            });
        }

        return new PreparationPlan
        {
            Replays = refreshed.AsReadOnly(),
            Assignments = assignments.AsReadOnly(),
            Downloads = selection.Builds,
            PendingDownloads = reusedBuilds.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value).ToArray(),
            Unresolved = unresolved.AsReadOnly(),
            Summary = new PlanSummary
            {
                ReplayCount = refreshed.Count,
                ReadyCount = readyCount,
                DownloadReplayCount = downloads.Count,
                PendingReplayCount = pendingReplayCount,
                UnresolvedCount = unresolved.Count,
                DownloadCount = selectedBuilds.Count,
                EstimatedDownloadGiB = SumOrUnknown(selection.Builds.Select(build => build.EstimatedDownloadGiB)),
                EstimatedDiskGiB = SumOrUnknown(selection.Builds.Select(build => build.EstimatedDiskGiB)),
                IsMinimumDownloadCount = selection.IsExact
            }
        };
    }

    private IReadOnlyList<VerifiedAlternate> GetAlternates(ReplayEntry replay)
    {
        var stamp = ReadStamp(replay.Path);
        if (alternateCache.TryGetValue(replay.Path, out var cached) && cached.Stamp == stamp
            && cached.Version == replay.Version)
            return cached.Proofs;
        var proofs = index.FindVerifiedAlternates(replay.Version, replay.Path).ToArray();
        if (stamp != ReadStamp(replay.Path))
            throw new IOException("录像正在变化，稍后重新读取。");
        alternateCache[replay.Path] = new CachedAlternate(stamp, replay.Version!, proofs);
        return proofs;
    }

    private IEnumerable<CompatibilityRule> FindRules(ReplayEntry replay, IEnumerable<VerifiedAlternate> samples)
    {
        foreach (var sample in samples)
        {
            if (sample.ResourceProfile != ClientCatalog.FullProfile) continue;
            yield return new CompatibilityRule(Build(index.FindBuild(sample.ClientBuildId)) with { Profile = sample.ResourceProfile },
                CompatibilityEvidence.VerifiedSample, sample.ClientExecutableSha256, sample.ClientManifestSha256);
        }
        foreach (var range in index.FindVerifiedRanges(replay.Version, replay.Protocol, replay.Map))
        {
            if (range.ResourceProfile != ClientCatalog.FullProfile) continue;
            yield return new CompatibilityRule(Build(index.FindBuild(range.ClientBuildId)) with { Profile = range.ResourceProfile },
                CompatibilityEvidence.VerifiedRange, range.ClientExecutableSha256, range.ClientManifestSha256);
        }
    }

    private bool MatchesProof(InstalledClient client, CompatibilityRule rule)
    {
        try
        {
            string manifest = Path.Combine(client.Path, "warthunder.yup");
            var exeStamp = ReadStamp(client.ExecutablePath);
            var manifestStamp = ReadStamp(manifest);
            if (clientDigestCache.TryGetValue(client.Path, out var cached)
                && PathComparer.Equals(cached.ExecutablePath, client.ExecutablePath)
                && cached.Executable == exeStamp && cached.Manifest == manifestStamp)
                return cached.Matches(rule);

            using var executableStream = File.OpenRead(client.ExecutablePath);
            using var manifestStream = File.OpenRead(manifest);
            var proof = new CachedClientDigest(client.ExecutablePath, exeStamp, manifestStamp,
                VersionIndex.ComputeSha256(executableStream), VersionIndex.ComputeSha256(manifestStream));
            if (exeStamp != ReadStamp(client.ExecutablePath) || manifestStamp != ReadStamp(manifest))
                return false;
            clientDigestCache[client.Path] = proof;
            return proof.Matches(rule);
        }
        catch (Exception error) when (IsFileError(error))
        {
            return false;
        }
    }

    private static bool ContainsMap(InstalledClient client, string? map)
    {
        try
        {
            return ClientCatalog.HasFile(client.ExecutablePath)
                && LegacyClient(client).GetMissingReplayResource(map) is null;
        }
        catch (Exception error) when (IsFileError(error))
        {
            return false;
        }
    }

    private static ClientInfo LegacyClient(InstalledClient client)
        => new(client.Path, client.ExecutablePath, client.Version, client.Profile, client.MissingCoreResource);

    private InstalledClient Installed(ClientInfo client)
    {
        var installed = new InstalledClient
        {
            Id = IdForPath(client.DirectoryPath),
            Path = client.DirectoryPath,
            ExecutablePath = client.ExecutablePath,
            Version = client.GameVersion,
            Profile = client.ResourceProfile,
            DisplayName = client.DisplayName,
            HasCoreResources = client.HasCoreResources,
            MissingCoreResource = client.MissingCoreResource,
            ExecutableStamp = OptionalStamp(client.ExecutablePath),
            ManifestStamp = OptionalStamp(Path.Combine(client.DirectoryPath, "warthunder.yup"))
        };
        if (!installed.HasCoreResources || installed.Version is null
            || ReadInstallIdentity(client.DirectoryPath) is not { } identity)
            return installed;
        if (identity.Profile != ClientCatalog.FullProfile || !string.IsNullOrEmpty(identity.ProfileManifestSha256))
            return installed with { HasCoreResources = false, MissingCoreResource = "缺少完整的客户端文件" };
        if (identity.GameVersion != installed.Version
            || (identity.Profile != installed.Profile
                && installed.Profile != WTReplay.ClientCatalog.UnknownProfile)
            || index.FindBuild(identity.BuildId) is not { } indexedBuild || indexedBuild.GameVersion != identity.GameVersion
            || indexedBuild.ProgramManifestId != identity.ProgramManifest || indexedBuild.ResourceManifestId != identity.ResourceManifest)
            return installed;

        var build = Build(indexedBuild);
        var proof = new CompatibilityRule(build, CompatibilityEvidence.ExactVersion,
            identity.ExecutableSha256, identity.ManifestSha256);
        if (!MatchesProof(installed, proof))
            return installed;

        return installed with
        {
            BuildId = identity.BuildId,
            Profile = identity.Profile,
            DisplayName = installed.Profile == identity.Profile ? installed.DisplayName
                : $"{installed.DisplayName} · 完整版"
        };
    }

    private static BuildInstallIdentity? ReadInstallIdentity(string directory)
    {
        try
        {
            using var stream = File.OpenRead(Path.Combine(directory, InstallMarkerFileName));
            if (stream.Length > InstallMarkerSizeLimit)
                return null;
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("Identity", out var identity))
                return null;
            return identity.Deserialize<BuildInstallIdentity>();
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            return null;
        }
    }

    private static BuildSpec Build(VersionRecord version) => new()
    {
        SteamRecordedOn = RecordedOn(version),
        Id = version.BuildId,
        GameVersion = version.GameVersion,
        ProgramManifest = version.ProgramManifestId,
        ResourceManifest = version.ResourceManifestId,
        EstimatedDiskGiB = version.EstimatedFullDiskGiB,
        EstimatedDownloadGiB = version.EstimatedFullDownloadGiB,
        PlaybackStatus = version.PlaybackStatus
    };

    private static BuildSpec Build(HistoricalBuildCandidate candidate) => new()
    {
        SteamRecordedOn = candidate.RecordedOn,
        Id = candidate.BuildId,
        GameVersion = candidate.GameVersion!,
        ProgramManifest = candidate.ProgramManifest,
        ResourceManifest = candidate.ResourceManifest,
        PlaybackStatus = "通过 Steam Manifest 与 warthunder.yup 核对的历史构建，兼容性尚未验证"
    };

    private string ReplayCatalogGap(string version)
    {
        if (historicalBuilds.Any(candidate => candidate.GameVersion == version
                && candidate.Status == HistoricalBuildResolutionStatus.SteamRejected))
            return $"已在录像版号 {version} 对应的历史清单上查询 Steam，但 Steam 明确拒绝提供这些文件。";

        if (historicalBuilds.Any(candidate => candidate.GameVersion == version
                && candidate.Status == HistoricalBuildResolutionStatus.RetryableFailure))
            return $"历史构建 {version} 的 Steam 查询失败，可在恢复 Steam 会话和网络后重试。";

        if (historicalBuilds.Any(candidate => candidate.Status == HistoricalBuildResolutionStatus.Discovered))
            return $"已发现更早的 Steam 历史构建，尚未从对应 warthunder.yup 核实录制版号 {version}。";

        return $"现有 Steam 历史日志及构建目录中没有已核实的 {version} 客户端候选。可在 Steam 继续发现更早构建，或手动选择已安装客户端播放。";
    }

    private static DateOnly? RecordedOn(VersionRecord version) => version.SteamRecordedOn is string date
        ? DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

    private static double? SumOrUnknown(IEnumerable<double?> costs)
    {
        double total = 0;
        foreach (var cost in costs)
        {
            if (cost is null)
                return null;
            total += cost.Value;
        }
        return total;
    }

    private static string IdForPath(string path)
        => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;

    private static bool IsFileError(Exception error)
        => error is IOException or InvalidDataException or UnauthorizedAccessException
            or SecurityException or ArgumentException or NotSupportedException;

    private static string FileErrorMessage(Exception error) => error switch
    {
        FileNotFoundException or DirectoryNotFoundException => "找不到此路径。文件可能已移动或所在磁盘未连接。",
        UnauthorizedAccessException or SecurityException => "没有读取此路径的权限。",
        _ => error.Message
    };

    private static ClientFileStamp ReadStamp(string path)
    {
        var file = new FileInfo(path);
        return new ClientFileStamp(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
    }

    private static ClientFileStamp? OptionalStamp(string path)
    {
        try
        {
            return ReadStamp(path);
        }
        catch (Exception error) when (IsFileError(error))
        {
            return null;
        }
    }

    private sealed record CachedAlternate(ClientFileStamp Stamp, string Version, IReadOnlyList<VerifiedAlternate> Proofs);

    private sealed record CompatibilityRule(BuildSpec Build, CompatibilityEvidence Evidence,
        string ExecutableSha256, string ManifestSha256)
    {
        public bool AppliesTo(string? version, string profile) => version == Build.GameVersion && profile == Build.Profile;
    }

    private sealed record CachedClientDigest(string ExecutablePath, ClientFileStamp Executable,
        ClientFileStamp Manifest, string ExecutableSha256, string ManifestSha256)
    {
        public bool Matches(CompatibilityRule rule)
            => string.Equals(ExecutableSha256, rule.ExecutableSha256, StringComparison.OrdinalIgnoreCase)
                && string.Equals(ManifestSha256, rule.ManifestSha256, StringComparison.OrdinalIgnoreCase);
    }
}
