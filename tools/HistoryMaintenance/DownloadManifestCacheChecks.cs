using System.Reflection;
using System.Text;
using WTReplay.Core;
using WTReplay.Infrastructure;

internal static partial class HistoryMaintenanceSelfTests
{
    private static async Task CheckDownloadManifestCache(string fixture, BuildSpec build,
        FixtureFile[] programFiles, FixtureFile[] resourceFiles)
    {
        string root = Directory.CreateDirectory(Path.Combine(fixture, "download-cache")).FullName;
        var repository = new LibraryRepository(Path.Combine(root, "data", "library.db"));
        var downloads = new DownloadService(repository);
        string applicationCache = Directory.CreateDirectory(Path.Combine(root, "data", "historical-metadata",
            "steam", "depotcache")).FullName;
        string steamRoot = Directory.CreateDirectory(Path.Combine(root, "desktop-steam")).FullName;
        string steamCache = Directory.CreateDirectory(Path.Combine(steamRoot, "depotcache")).FullName;
        string secondaryCache = Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps", "depotcache")).FullName;
        var steam = new SteamInstallation(Path.Combine(steamRoot, "steam.exe"), steamRoot);
        File.WriteAllBytes(steam.Exe, []);
        repository.SetSetting("steamExePath", steam.Exe);
        string programName = $"236394_{build.ProgramManifest}.manifest";
        string resourceName = $"236391_{build.ResourceManifest}.manifest";
        string applicationProgram = Path.Combine(applicationCache, programName);
        string applicationResource = Path.Combine(applicationCache, resourceName);
        byte[] program = CreateSteamManifest(236394, ulong.Parse(build.ProgramManifest), programFiles);
        byte[] resource = CreateSteamManifest(236391, ulong.Parse(build.ResourceManifest), resourceFiles);
        File.WriteAllBytes(applicationProgram, program);
        File.WriteAllBytes(applicationResource, resource);

        var manifests = ReadDownloadManifests(downloads, steam, build);
        Check(manifests.Program?.Files.Count == programFiles.Length
            && manifests.Resource?.Files.Count == resourceFiles.Length,
            "Downloads ignored the application metadata cache when Steam had no manifests.");
        var job = repository.Enqueue(build, root);
        string work = Directory.CreateDirectory(Path.Combine(root, ".downloads", job.Id)).FullName;
        await InvokeDownload<Task>(downloads, "ObtainMetadata", steam, repository.GetSavedJob(job.Id)!, work,
            manifests, CancellationToken.None);
        Check(repository.GetSavedJob(job.Id)!.Checkpoint.Pending is null && !File.Exists(steam.ConsoleLog),
            "Complete cached manifests submitted an unnecessary Steam metadata request.");

        // Exercise the normal installed-client verification entry point with no Steam cache.
        string clientRoot = Directory.CreateDirectory(Path.Combine(root, "installed-client")).FullName;
        foreach (var file in programFiles.Concat(resourceFiles))
        {
            string path = DepotManifest.SafePath(clientRoot, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, file.Bytes);
        }
        var client = new InstalledClient
        {
            Id = "cache-fixture", Path = clientRoot, Version = build.GameVersion,
            Profile = WTReplay.ClientCatalog.FullProfile
        };
        var verified = await downloads.VerifyClientAsync(client, indexedBuilds: [build]);
        Check(verified.Success, "Installed-client verification failed to reuse application manifests.");
        File.WriteAllBytes(DepotManifest.SafePath(clientRoot, programFiles[0].Path), new byte[programFiles[0].Bytes.Length]);
        verified = await downloads.VerifyClientAsync(client, indexedBuilds: [build]);
        Check(!verified.Success, "Application cache reuse bypassed the installed file SHA-1 check.");

        File.Move(applicationProgram, Path.Combine(steamCache, programName));
        manifests = ReadDownloadManifests(downloads, steam, build);
        Check(manifests.Program is not null && manifests.Resource is not null,
            "A build with one manifest in each cache could not be resolved.");
        File.Move(applicationResource, Path.Combine(secondaryCache, resourceName));
        manifests = ReadDownloadManifests(downloads, steam, build);
        Check(manifests.Program is not null && manifests.Resource is not null,
            "Downloads no longer supported both original Steam cache locations.");
        File.WriteAllBytes(applicationProgram, [1, 2, 3]);
        File.WriteAllBytes(applicationResource, CreateSteamManifest(236391,
            ulong.Parse(build.ResourceManifest) + 1, resourceFiles));
        File.WriteAllBytes(Path.Combine(steamCache, resourceName), [1, 2, 3]);
        manifests = ReadDownloadManifests(downloads, steam, build);
        Check(manifests.Program is not null && manifests.Resource is not null,
            "A corrupt or wrong-ID cache hid a valid copy in another cache location.");
        try
        {
            _ = DepotManifest.TryRead(Path.Combine(root, "data", "historical-metadata", "steam"),
                236394, build.ProgramManifest);
            throw new InvalidOperationException("Strict manifest reads silently accepted a corrupt cache.");
        }
        catch (InvalidDataException) { }
        File.Delete(Path.Combine(steamCache, programName));
        File.Delete(Path.Combine(secondaryCache, resourceName));
        manifests = ReadDownloadManifests(downloads, steam, build);
        Check(manifests.Program is null && manifests.Resource is null,
            "Unusable cached metadata was accepted as a valid download manifest.");
        File.WriteAllBytes(applicationProgram, program);
        File.WriteAllBytes(applicationResource, resource);
        using (new FileStream(applicationProgram, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            File.WriteAllBytes(Path.Combine(steamCache, programName), program);
            Check(ReadDownloadManifests(downloads, steam, build).Program is not null,
                "An unreadable application cache prevented fallback to Steam.");
        }
        File.Delete(Path.Combine(steamCache, programName));

        // Resume a completed transfer after a process restart with only application manifests.
        var pending = new PendingDepot(236394, build.ProgramManifest, false, new LogPosition(0, "fixture"),
            DateTimeOffset.UtcNow, true, null, TransferId: "cache-regression", SteamExePath: steam.Exe);
        repository.SaveJob(job, new JobCheckpoint { Pending = pending });
        string transfer = Directory.CreateDirectory(Path.Combine(work, "transfer-236394-cache-regression")).FullName;
        foreach (var file in programFiles)
        {
            string path = DepotManifest.SafePath(transfer, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, file.Bytes);
        }
        var reopened = new LibraryRepository(repository.DatabasePath);
        var resumed = new DownloadService(reopened);
        Check(await InvokeDownload<Task<bool>>(resumed, "Follow", steam, reopened.GetSavedJob(job.Id)!, work,
            CancellationToken.None), "A completed transfer could not resume using application manifests.");
        Check(reopened.GetSavedJob(job.Id) is { Checkpoint.Pending: null } saved
            && saved.Checkpoint.CompletedDepots.Contains(236394u),
            "Resumed transfer verification did not persist its completed depot.");
        foreach (var file in programFiles)
            Check(await new DepotFile(file.Path.Replace('/', Path.DirectorySeparatorChar), file.Bytes.Length, file.Sha1)
                .MatchesAsync(Path.Combine(work, "depot-236394"), default),
                "Resumed transfer changed a verified file.");
        await CheckFullBatchRecovery(reopened, resumed, steam, job, work, resourceFiles);
        Console.WriteLine("PASS download application cache, Steam fallback, corrupt/locked/identity checks, SHA-1 and transfer recovery");
    }

    private static async Task CheckFullBatchRecovery(LibraryRepository repository, DownloadService downloads,
        SteamInstallation steam, DownloadJob job, string work, FixtureFile[] resourceFiles)
    {
        var build = job.Build;
        int queued = repository.GetJobs().Count;
        try
        {
            await downloads.PrepareAsync([build with { Profile = "obsolete" }], job.StorageRoot);
            throw new InvalidOperationException("The download queue accepted an obsolete installation format.");
        }
        catch (InvalidDataException) { }
        Check(repository.GetJobs().Count == queued, "An unsupported request changed the download queue.");

        string path = resourceFiles[0].Path;
        var pending = new PendingDepot(236391, build.ResourceManifest, false, new LogPosition(0, "fixture"),
            DateTimeOffset.UtcNow, true, path, TransferId: Guid.NewGuid().ToString("N"), SteamExePath: steam.Exe);
        var selected = downloads.ReadFullBatch(steam, build, pending);
        Check(selected.Length == 1 && selected[0].Path.Replace(Path.DirectorySeparatorChar, '/') == path
            && selected[0].Sha1.AsSpan().SequenceEqual(resourceFiles[0].Sha1),
            "A resumed full-profile batch did not select exactly the file bound to its manifest.");
        foreach (var invalid in new[]
        {
            pending with { Manifest = build.ProgramManifest },
            pending with { Depot = 236394, Manifest = build.ProgramManifest },
            pending with { Filter = path + ";" + path },
            pending with { Filter = "content/*" },
            pending with { TransferId = "../different-transfer" },
            pending with { Baseline = "30100" }
        })
        {
            try
            {
                downloads.ReadFullBatch(steam, build, invalid);
                throw new InvalidOperationException("The full profile accepted an invalid persisted batch.");
            }
            catch (InvalidDataException) { }
        }

        var legacy = pending with { Filter = null, Baseline = "30100" };
        repository.SaveJob(job, new JobCheckpoint { Pending = legacy, CompletedDepots = [236394] });
        string transfer = Directory.CreateDirectory(Path.Combine(work, $"transfer-236391-{legacy.TransferId}")).FullName;
        string target = Path.Combine(work, "depot-236391");
        var valid = resourceFiles[1]; // The missing first Manifest path must not prevent recovery of later files.
        var corrupt = resourceFiles[2];
        string good = DepotManifest.SafePath(transfer, valid.Path);
        string bad = DepotManifest.SafePath(transfer, corrupt.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(good)!);
        Directory.CreateDirectory(Path.GetDirectoryName(bad)!);
        File.WriteAllBytes(good, valid.Bytes);
        File.WriteAllBytes(bad, Enumerable.Repeat((byte)0, corrupt.Bytes.Length).ToArray());
        Check(await InvokeDownload<Task<bool>>(downloads, "Follow", steam, repository.GetSavedJob(job.Id)!, work,
            CancellationToken.None), "The finished legacy delta could not be settled in the normal recovery path.");
        var saved = repository.GetSavedJob(job.Id)!;
        Check(saved.Checkpoint.Pending is null && saved.Checkpoint.CompletedDepots.SequenceEqual(new[] { 236394u })
            && !File.Exists(steam.ConsoleLog), "Legacy settlement marked missing files complete or sent a Steam command.");
        Check(!File.Exists(good) && File.ReadAllBytes(DepotManifest.SafePath(target, valid.Path)).SequenceEqual(valid.Bytes)
            && File.Exists(bad) && !File.Exists(DepotManifest.SafePath(target, corrupt.Path)),
            "Legacy settlement did not salvage valid late files while rejecting corrupt files.");
        Console.WriteLine("PASS full-profile batch recovery binding and legacy delta settlement");
    }

    private static (DepotManifest? Program, DepotManifest? Resource) ReadDownloadManifests(
        DownloadService downloads, SteamInstallation steam, BuildSpec build) =>
        InvokeDownload<(DepotManifest?, DepotManifest?)>(downloads, "ReadManifests", steam, build);

    private static T InvokeDownload<T>(DownloadService downloads, string method, params object[] arguments)
    {
        try
        {
            return (T)typeof(DownloadService).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(downloads, arguments)!;
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private static byte[] CreateDownloadManifest(uint depot, ulong manifest, IReadOnlyList<DepotFile> files)
    {
        using var payload = new MemoryStream();
        foreach (var file in files)
        {
            using var entry = new MemoryStream();
            WriteBytes(entry, 1, Encoding.UTF8.GetBytes(file.Path));
            WriteVarint(entry, 2, (ulong)file.Size);
            WriteBytes(entry, 5, file.Sha1);
            WriteBytes(payload, 1, entry.ToArray());
        }
        using var metadata = new MemoryStream();
        WriteVarint(metadata, 1, depot);
        WriteVarint(metadata, 2, manifest);
        WriteVarint(metadata, 5, (ulong)files.Sum(file => file.Size));
        using var result = new MemoryStream();
        WriteSection(result, PayloadMagic, payload.ToArray());
        WriteSection(result, MetadataMagic, metadata.ToArray());
        WriteSection(result, SignatureMagic, []);
        WriteUInt32(result, EndMagic);
        return result.ToArray();
    }
}
