using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WTReplay.Core;

string output = args.Length == 1 ? Path.GetFullPath(args[0]) : throw new ArgumentException("Provide a test output directory.");
string fixture = Path.Combine(output, "core-regression-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixture);

try
{
    const string primaryVersion = "2.57.1.126";
    const string bulkVersion = "2.61.0.37";
    const string rangeVersion = "2.57.1.130";
    const string sampleVersion = "2.57.1.132";
    const string unprovenVersion = "2.57.1.140";
    const uint protocol = 0x18C0B;
    const string map = "levels/sinai.bin";
    string replays = Directory.CreateDirectory(Path.Combine(fixture, "replays")).FullName;
    string nested = Directory.CreateDirectory(Path.Combine(replays, "other maps")).FullName;
    for (int i = 0; i < 41; i++)
        PutReplay(nested, $"bulk-{i:D2}.wrpl", bulkVersion, 0x18C2D, map, 1);

    string sample = PutReplay(replays, "sample.wrpl", sampleVersion, protocol, map, 1);
    string impostor = PutReplay(replays, "impostor.wrpl", sampleVersion, protocol, map, 2);
    string oldReplay = PutReplay(replays, "old.wrpl", primaryVersion, 0x18BEC, map, 1);
    string newLayout = PutReplay(replays, "new-layout.wrpl", primaryVersion, 0x19888, map, 1);
    string matching = PutReplay(replays, "exact version.wrpl", primaryVersion, protocol, map, 1);
    string range = PutReplay(replays, "range.wrpl", rangeVersion, protocol, map, 1);
    string wrongMap = PutReplay(replays, "wrong-map.wrpl", rangeVersion, protocol, "levels/wrong.bin", 1);
    string invalidMap = PutReplay(replays, "invalid-map.wrpl", rangeVersion, protocol, "levels/../outside.bin", 1);
    string wrongProtocol = PutReplay(replays, "wrong-protocol.wrpl", rangeVersion, 0x18C2D, map, 1);
    string sameProtocol = PutReplay(replays, "same-protocol.wrpl", unprovenVersion, protocol, map, 1);
    string corrupt = Path.Combine(replays, "bad.wrpl");
    File.WriteAllBytes(corrupt, [1, 2, 3]);
    string irrelevant = Path.Combine(replays, "track.txt");
    File.WriteAllText(irrelevant, "not a replay");

    string managed = Directory.CreateDirectory(Path.Combine(fixture, "clients")).FullName;
    string installedPath = PutClient(managed, "client", primaryVersion, map);
    string alternateYup = PutClient(fixture, "alternate-yup", primaryVersion, map);
    string alternateManifest = Path.Combine(alternateYup, "warthunder.yup");
    File.WriteAllText(alternateManifest, $"d4:infode7:version{primaryVersion.Length}:{primaryVersion}e", Encoding.ASCII);
    Check(WTReplay.ClientCatalog.Inspect(alternateYup).GameVersion == primaryVersion,
        "An installed client with a root YUP version was not recognized.");
    File.WriteAllText(alternateManifest, $"d4:infode3:yupd7:version{primaryVersion.Length}:{primaryVersion}ee", Encoding.ASCII);
    Check(WTReplay.ClientCatalog.Inspect(alternateYup).GameVersion == primaryVersion,
        "An installed client with a legacy yup.version was not recognized.");
    File.WriteAllText(alternateManifest, $"d4:infod7:version{primaryVersion.Length}:{primaryVersion}e3:yupd7:version{rangeVersion.Length}:{rangeVersion}ee", Encoding.ASCII);
    Check(WTReplay.ClientCatalog.Inspect(alternateYup).GameVersion == primaryVersion,
        "A fallback version displaced the primary info.version field.");
    string noMap = PutClient(managed, "no-map", primaryVersion, "levels/other.bin");
    var executable = Path.Combine(installedPath, "win64", "aces.exe");
    var manifest = Path.Combine(installedPath, "warthunder.yup");
    string index = Path.Combine(fixture, "versions.json");
    File.WriteAllText(index, JsonSerializer.Serialize(new
    {
        schemaVersion = 1,
        versions = new[] { Build(primaryVersion, "101", 2), Build(bulkVersion, "102", null), Build(rangeVersion, "103", 1) },
        verifiedAlternates = new[]
        {
            new
            {
                recordedVersion = sampleVersion,
                clientVersion = primaryVersion,
                clientBuildId = "101",
                resourceProfile = "full",
                sampleName = "sample.wrpl",
                sampleBytes = new FileInfo(sample).Length,
                sha256 = Digest(sample),
                clientExecutableSha256 = Digest(executable),
                clientManifestSha256 = Digest(manifest)
            }
        },
        verifiedRanges = new[]
        {
            new
            {
                recordedVersions = new[] { rangeVersion },
                clientBuildId = "101",
                resourceProfile = "full",
                protocol,
                maps = new[] { map },
                source = "Synthetic regression fixture",
                verifiedOn = "2026-12-02",
                clientExecutableSha256 = Digest(executable),
                clientManifestSha256 = Digest(manifest)
            }
        }
    }));
    var service = new ReplayService(index);
    string historyCatalogPath = Path.Combine(fixture, "historical-builds.json");
    var verifiedCatalog = HistoricalBuildCatalog.MergeAndSave(historyCatalogPath,
    [
        new HistoricalBuildCandidate
        {
            BuildId = "105",
            RecordedOn = new DateOnly(2026, 3, 19),
            ProgramManifest = "205",
            ResourceManifest = "305",
            SourceEvidence = "history.json:1",
            GameVersion = unprovenVersion,
            Status = HistoricalBuildResolutionStatus.Verified
        }
    ]);
    File.SetLastWriteTimeUtc(historyCatalogPath, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    var lastWrite = File.GetLastWriteTimeUtc(historyCatalogPath);
    var unchangedCatalog = HistoricalBuildCatalog.MergeAndSave(historyCatalogPath,
        [verifiedCatalog[0] with { Status = HistoricalBuildResolutionStatus.Discovered, GameVersion = null }]);
    Check(unchangedCatalog.SequenceEqual(verifiedCatalog) && File.GetLastWriteTimeUtc(historyCatalogPath) == lastWrite,
        "An unchanged historical catalog keeps its verified record and is not rewritten.");
    var retryableCandidates = Enumerable.Range(400, 8).Select(id => new HistoricalBuildCandidate
    {
        BuildId = id.ToString(),
        RecordedOn = new DateOnly(2026, 1, 1),
        ProgramManifest = (id + 1000).ToString(),
        ResourceManifest = (id + 2000).ToString(),
        SourceEvidence = "retryable-test",
        Status = HistoricalBuildResolutionStatus.RetryableFailure
    }).ToArray();
    var undiscoveredCandidates = Enumerable.Range(500, 8).Select(id => new HistoricalBuildCandidate
    {
        BuildId = id.ToString(),
        RecordedOn = new DateOnly(2026, 1, 2),
        ProgramManifest = (id + 1000).ToString(),
        ResourceManifest = (id + 2000).ToString(),
        SourceEvidence = "discovered-test",
        Status = HistoricalBuildResolutionStatus.Discovered
    }).ToArray();
    var verificationBatch = HistoricalBuildCatalog.SelectVerificationCandidates(
        retryableCandidates.Concat(undiscoveredCandidates),
        candidate => candidate.Status == HistoricalBuildResolutionStatus.RetryableFailure ? 0 : 100);
    Check(verificationBatch.Count == 16
        && verificationBatch.Take(8).All(candidate => candidate.Status == HistoricalBuildResolutionStatus.Discovered),
        "Retryable Steam failures starved candidates that had not been checked yet.");

    var discoveredService = new ReplayService(index, historyCatalogPath);
    Check(discoveredService.GetBuildsForVersion(unprovenVersion).Single().Id == "105"
        && discoveredService.GetAvailableBuilds().Any(build => build.Id == "105"),
        "A Steam-verified historical build was not exposed to the existing replay install planner.");
    var discoveredPlan = await discoveredService.PlanAsync([new ReplayEntry { Path = sameProtocol }], []);
    Check(discoveredPlan.Downloads.Single().Id == "105",
        "A replay without an indexed build did not select its verified history-catalog build.");

    string dateIndex = Path.Combine(fixture, "build-dates.json");
    File.WriteAllText(dateIndex, JsonSerializer.Serialize(new
    {
        schemaVersion = 1,
        versions = new[] { Build(primaryVersion, "201", null), Build(bulkVersion, "202", null, "2026-11-22"),
            Build("2.61.0.55", "203", null, "2026-12-01"), Build(bulkVersion, "204", null, "2026-11-23") },
        verifiedAlternates = Array.Empty<object>()
    }));
    var dated = new ReplayService(dateIndex);
    var catalog = dated.GetAvailableBuilds();
    var byVersion = new InstalledClient { Version = "2.61.0.55" };
    Check(catalog.Select(b => b.Id).SequenceEqual(["203", "204", "202", "201"]) && catalog[^1].SteamRecordedOn is null,
        "Manual installation offers every indexed build in recorded-date order, including undated ones");
    Check(dated.GetClientRecordedOn(byVersion) == new DateOnly(2026, 12, 1)
        && dated.GetClientRecordedOn(byVersion with { Version = bulkVersion }) is null
        && dated.GetClientRecordedOn(byVersion with { Version = bulkVersion, BuildId = "202" }) == new DateOnly(2026, 11, 22)
        && dated.GetClientRecordedOn(byVersion with { BuildId = "202" }) is null,
        "A client date follows its build or its unambiguous version");
    var imported = await service.ImportWithDetailsAsync([replays, matching, irrelevant]);
    Check(imported.Entries.Count == 52 && imported.DuplicatePathCount == 1 && imported.Issues.Count == 1,
        "Recursive import, invalid recording and explicit duplicate");

    ReplayEntry Entry(string path) => imported.Entries.Single(entry => entry.Path == path);
    Check(Entry(oldReplay) is { State: ReplayState.UnknownVersion, Map: map, Date: not null } &&
        Entry(newLayout) is { State: ReplayState.UnknownVersion, Map: null } &&
        Entry(corrupt) is { State: ReplayState.Invalid, Error: not null } &&
        Entry(invalidMap) is { State: ReplayState.Invalid, Error: not null }, "Old, unknown, corrupt and invalid map paths");

    var clients = await service.DiscoverClientsAsync(managed, [installedPath, Path.Combine(fixture, "absent")]);
    Check(clients.Count == 2 && clients.All(client => client.Profile == "full"), "Read-only client discovery");
    string secondRoot = Path.Combine(fixture, "second-library");
    string extraClient = PutClient(secondRoot, "extra", primaryVersion, map);
    var overlappingClients = await service.DiscoverClientsInRootsAsync(
        [managed, managed + Path.DirectorySeparatorChar, secondRoot, Path.Combine(fixture, "absent")],
        [installedPath + Path.DirectorySeparatorChar, noMap, extraClient]);
    Check(overlappingClients.Count == 3 && overlappingClients.Any(client => client.Path == extraClient)
        && overlappingClients.Where(client => client.Path != extraClient).SequenceEqual(clients),
        "Discovery scans both libraries and deduplicates registered paths and repeated roots.");
    string preferredPath = Path.Combine(managed, "ClIeNt");
    if (OperatingSystem.IsWindows() && Directory.Exists(preferredPath))
    {
        var registeredSpelling = await service.DiscoverClientsInRootsAsync([managed], [preferredPath]);
        Check(registeredSpelling.Count == 2 && registeredSpelling.Any(client => client.Path == preferredPath),
            "Discovery keeps the casing of a registered Windows path.");
    }
    var installed = clients.Single(client => client.Path == installedPath);
    var badClient = clients.Single(client => client.Path == noMap);
    var plan = await service.PlanAsync(imported.Entries, clients);
    Check(plan.Summary is { ReplayCount: 52, ReadyCount: 3, DownloadReplayCount: 43, UnresolvedCount: 6,
        DownloadCount: 2, EstimatedDownloadGiB: null, IsMinimumDownloadCount: true }, "Complete batch plan");
    Check(plan.Assignments.Count(assignment => assignment.BuildId == "102") == 41, "41 recordings use one download");
    Check(plan.Assignments.Single(assignment => assignment.ReplayId == Entry(sample).Id)
        is { Evidence: CompatibilityEvidence.VerifiedSample, ClientId: not null }, "Verified sample uses local installation");
    Check(plan.Assignments.Single(assignment => assignment.ReplayId == Entry(range).Id)
        is { Evidence: CompatibilityEvidence.VerifiedRange, ClientId: not null }, "Explicit range uses local installation");
    Check(plan.Unresolved.Any(entry => entry.Path == impostor) && plan.Unresolved.Any(entry => entry.Path == sameProtocol),
        "Another replay with this patch, same protocol or size cannot inherit sample evidence");
    Check(plan.Assignments.Where(assignment => assignment.ReplayId == Entry(wrongMap).Id
        || assignment.ReplayId == Entry(wrongProtocol).Id).All(assignment => assignment is
        { ClientId: null, BuildId: "103", Evidence: CompatibilityEvidence.ExactVersion }), "Range map and protocol gates");

    var minimal = await service.PlanAsync([Entry(range), Entry(sample), Entry(matching)], []);
    Check(minimal.Downloads.Single().Id == "101" && minimal.Summary.IsMinimumDownloadCount,
        "Different recording versions share one evidenced build");
    var tie = await service.PlanAsync([Entry(range)], []);
    Check(tie.Downloads.Single().Id == "103", "Equal client counts prefer the smaller known download");
    var pendingBuild = service.GetBuildsForVersion(primaryVersion).Single();
    var pendingPlan = await service.PlanAsync([Entry(range), Entry(sample), Entry(wrongMap)], [], [pendingBuild]);
    Check(pendingPlan.Summary is { ReadyCount: 0, PendingReplayCount: 2, DownloadCount: 1, DownloadReplayCount: 1 }
        && pendingPlan.PendingDownloads.Single().Id == "101" && pendingPlan.Downloads.Single().Id == "103"
        && pendingPlan.Assignments.Count(assignment => assignment.HasPendingDownload) == 2,
        "An existing task covers exact or verified cross-patch candidates without adding a download");
    var stalePending = await service.PlanAsync([Entry(range)], [], [pendingBuild with { ResourceManifest = "1" }]);
    Check(stalePending.PendingDownloads.Count == 0 && stalePending.Downloads.Single().Id == "103",
        "A queued build with a mismatched manifest is not reused");
    var localFirst = await service.PlanAsync([Entry(range)], clients, [pendingBuild]);
    Check(localFirst.Summary is { ReadyCount: 1, PendingReplayCount: 0, DownloadCount: 0 },
        "A ready client takes precedence over a queued build");
    var missingMap = await service.PlanAsync([Entry(matching)], [badClient]);
    Check(missingMap.Summary.ReadyCount == 0 && missingMap.Downloads.Single().Id == "101",
        "Client with missing map is not ready");

    string downloadedPath = PutClient(managed, "downloaded", bulkVersion, map);
    var build = service.GetBuildsForVersion(bulkVersion).Single();
    var bulk = imported.Entries.First(entry => entry.Version == bulkVersion);
    var unmarked = service.InspectClient(downloadedPath);
    var unmarkedPlan = await service.PlanAsync([bulk], [unmarked]);
    Check(unmarked is { BuildId: null, Profile: "unknown" }
        && unmarkedPlan.Assignments.Single() is { ClientId: not null, Evidence: CompatibilityEvidence.ExactVersion },
        "A local copy without an install marker retains exact-version compatibility");
    string marker = Path.Combine(downloadedPath, ".wtreplay-install.json");
    var identity = ReplayService.CreateInstallIdentity(downloadedPath, build);
    File.WriteAllText(marker, JsonSerializer.Serialize(new { Identity = identity }));
    var downloaded = (await service.DiscoverClientsAsync(managed)).Single(client => client.Path == downloadedPath);
    var reused = await service.PlanAsync([bulk], [downloaded]);
    Check(downloaded is { BuildId: "102", Profile: "full" }
        && reused.Downloads.Count == 0 && reused.Assignments.Single() is { BuildId: "102", ClientId: not null },
        "A verified installed Steam build is discovered and reused");
    var formerlyUnresolved = bulk with { State = ReplayState.Unresolved, Error = "Old issue", MatchedClientId = "old" };
    var newlyReady = await service.PlanAsync([formerlyUnresolved], [downloaded]);
    Check(newlyReady.Replays.Single() is { State: ReplayState.Recognized, Error: null, MatchedClientId: null }
        && newlyReady.Summary.ReadyCount == 1 && newlyReady.Unresolved.Count == 0,
        "A new plan drops stale assignment state from the refreshed replay metadata");

    File.WriteAllText(marker, JsonSerializer.Serialize(new { Identity = identity with { Profile = "obsolete" } }));
    var unsupported = service.InspectClient(downloadedPath);
    var unsupportedPlan = await service.PlanAsync([bulk], [unsupported]);
    Check(!unsupported.HasCoreResources && unsupportedPlan.Downloads.Single().Id == build.Id,
        "An obsolete install marker must not be reused for playback.");
    ExpectLaunchFailure<IOException>(() => service.CreateManualStartInfo(bulk, downloaded),
        "A previously selected client whose install marker became unsupported");

    File.WriteAllText(marker, JsonSerializer.Serialize(new { Identity = identity with { ResourceManifest = "1" } }));
    Check(service.InspectClient(downloadedPath) is { BuildId: null, Profile: "unknown" },
        "A mismatched resource manifest cannot identify an indexed build");
    File.WriteAllText(marker, JsonSerializer.Serialize(new { Identity = identity }));
    File.WriteAllBytes(downloaded.ExecutablePath, [2]);
    File.SetLastWriteTimeUtc(downloaded.ExecutablePath, DateTime.UtcNow.AddMinutes(-3));
    Check(service.InspectClient(downloadedPath) is { BuildId: null, Profile: "unknown" },
        "A changed executable invalidates the recorded build identity");

    var launch = service.CreateStartInfo(Entry(sample), installed);
    Check(launch.FileName == executable && launch.WorkingDirectory == installedPath && launch.Arguments.EndsWith("\""),
        "The launch descriptor retains full paths; no processes are started");
    var manual = service.CreateManualStartInfo(bulk, installed);
    Check(manual.FileName == executable && manual.WorkingDirectory == installed.Path && manual.Arguments.Contains(bulk.Path)
        && service.CreateManualStartInfo(Entry(oldReplay), installed).FileName == executable,
        "Explicit manual selection supports other versions and older replays without a version");
    ExpectLaunchFailure<InvalidOperationException>(() => service.CreateStartInfo(bulk, installed), "An unverified automatic cross-version launch");
    ExpectLaunchFailure<IOException>(() => service.CreateManualStartInfo(bulk, badClient), "A selected client missing the replay map");
    ExpectLaunchFailure<IOException>(() => service.CreateManualStartInfo(bulk, installed with
        { HasCoreResources = false, MissingCoreResource = "Failed SHA-1" }), "A selected client with failed file verification");
    ExpectLaunchFailure<InvalidDataException>(() => service.CreateManualStartInfo(Entry(corrupt), installed), "A corrupt replay");
    ExpectLaunchFailure<InvalidDataException>(() => service.CreateManualStartInfo(Entry(invalidMap), installed), "A replay with a traversal map path");
    ExpectLaunchFailure<IOException>(() => service.CreateManualStartInfo(bulk with { FileSize = 1 }, installed), "A changed replay");
    File.SetLastWriteTimeUtc(executable, DateTime.UtcNow.AddMinutes(-2));
    ExpectLaunchFailure<IOException>(() => service.CreateManualStartInfo(bulk, installed), "A changed manually selected executable");
    try
    {
        service.CreateStartInfo(Entry(matching), installed);
        throw new InvalidOperationException("A changed executable was accepted.");
    }
    catch (IOException) { }

    File.WriteAllBytes(sample, File.ReadAllBytes(impostor));
    File.SetLastWriteTimeUtc(sample, DateTime.UtcNow.AddMinutes(-4));
    var changedSample = await service.PlanAsync([Entry(sample)], clients);
    Check(changedSample.Unresolved.Count == 1 && changedSample.Replays.Single() is { Id: var id, LastWriteTimeUtc: var time }
        && id == Entry(sample).Id && time != Entry(sample).LastWriteTimeUtc,
        "Replacing a sampled recording invalidates its cache and returns the refreshed entry");
    File.Move(sample, sample + ".bak");
    var missingSample = await service.PlanAsync(changedSample.Replays, clients);
    Check(missingSample.Replays.Single().State == ReplayState.Invalid, "A vanished replay is marked invalid");
    File.Move(sample + ".bak", sample);
    var restoredSample = await service.PlanAsync(missingSample.Replays, clients);
    Check(restoredSample.Replays.Single().State == ReplayState.Recognized,
        "A restored replay is read again even when its timestamps are unchanged");
    Console.WriteLine("Core regression checks passed.");
}
finally
{
    Directory.Delete(fixture, recursive: true);
}

static object Build(string version, string id, double? size, string? recordedOn = null) => new
{
    gameVersion = version,
    steamRecordedOn = recordedOn,
    buildId = id,
    programManifestId = id + "10001",
    resourceManifestId = id + "10002",
    playbackStatus = "Synthetic regression fixture",
    estimatedFullDiskGiB = size,
    estimatedFullDownloadGiB = size
};

static string PutReplay(string folder, string name, string version, uint protocol, string map, byte payload)
{
    byte[] content = new byte[0x4D3];
    BinaryPrimitives.WriteUInt32LittleEndian(content, 0x1000ACE5);
    BinaryPrimitives.WriteUInt32LittleEndian(content.AsSpan(4), protocol);
    Encoding.UTF8.GetBytes(map).CopyTo(content, 8);
    Encoding.UTF8.GetBytes("sample").CopyTo(content, 0x18C);
    BinaryPrimitives.WriteUInt32LittleEndian(content.AsSpan(0x38C), 1_778_888_888);
    foreach (var (number, offset) in version.Split('.').Reverse().Select((number, i) => (number, 0x4CA + i * 2)))
        BinaryPrimitives.WriteUInt16LittleEndian(content.AsSpan(offset), ushort.Parse(number));
    content[^1] = payload;
    string path = Path.Combine(folder, name);
    File.WriteAllBytes(path, content);
    return path;
}

static string PutClient(string parent, string name, string version, string map)
{
    string root = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
    Directory.CreateDirectory(Path.Combine(root, "win64"));
    Directory.CreateDirectory(Path.Combine(root, "content"));
    Directory.CreateDirectory(Path.Combine(root, "levels"));
    foreach (string pack in new[] { "hq_tex", "pkg_cockpits" })
    {
        string res = Directory.CreateDirectory(Path.Combine(root, "content.hq", pack, "res")).FullName;
        File.WriteAllBytes(Path.Combine(res, "test.bin"), [1]);
    }
    File.WriteAllBytes(Path.Combine(root, "win64", "aces.exe"), [1]);
    File.WriteAllBytes(Path.Combine(root, "aces.vromfs.bin"), [1]);
    File.WriteAllBytes(Path.Combine(root, "game.vromfs.bin"), [1]);
    File.WriteAllBytes(Path.Combine(root, map), [1]);
    File.WriteAllText(Path.Combine(root, "warthunder.yup"), $"d4:infod7:version{version.Length}:{version}ee", Encoding.ASCII);
    return root;
}

static string Digest(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}

static void Check(bool condition, string scenario)
{
    if (!condition)
        throw new InvalidOperationException(scenario);
}

static void ExpectLaunchFailure<T>(Action launch, string scenario) where T : Exception
{
    try { launch(); }
    catch (T) { return; }
    throw new Exception(scenario + " was accepted.");
}
