using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using WTReplay.Core;
using WTReplay.Infrastructure;

internal static class HistoricalCatalogMaintenance
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal sealed record Options
    {
        public required string CatalogPath { get; init; }
        public required string SourceRoot { get; init; }
        public required string SteamExe { get; init; }
        public required string StateDirectory { get; init; }
        public string[] CatalogImports { get; init; } = [];
        public string[] CacheRoots { get; init; } = [];
        public string[] MirrorPaths { get; init; } = [];
        public bool CacheOnly { get; init; }
    }

    internal static async Task<int> RunAsync(string optionsPath)
    {
        Options? options = null;
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        int exitCode = 1;
        try
        {
            options = JsonSerializer.Deserialize<Options>(File.ReadAllBytes(optionsPath), JsonOptions)
                ?? throw new InvalidDataException("历史目录维护参数为空。");
            Directory.CreateDirectory(options.SourceRoot);
            Directory.CreateDirectory(options.StateDirectory);
            await using var lease = new FileStream(DepotManifest.SafePath(options.SourceRoot, ".verification.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var imported = options.CatalogImports.Distinct(StringComparer.OrdinalIgnoreCase)
                .SelectMany(HistoricalBuildCatalog.Load).ToArray();
            var existing = HistoricalBuildCatalog.Load(options.CatalogPath);
            var claims = VerifiedVersions(existing.Concat(imported));
            var steam = SteamInstallation.Detect(options.SteamExe);
            if (steam is not null)
            {
                options = options with { CacheRoots = options.CacheRoots.Concat(steam.FindGames()
                    .Select(game => game.Directory)).ToArray() };
                var scan = SteamHistoryBuildCatalog.ScanDetailed(steam.Root);
                imported = imported.Concat(scan.Candidates).ToArray();
                foreach (string warning in scan.Warnings) Write("warning", warning);
            }
            var discovered = imported.Select(candidate => candidate with
            {
                GameVersion = null, Status = HistoricalBuildResolutionStatus.Discovered, Detail = null
            });
            HistoricalBuildCatalog.MergeAndSave(options.CatalogPath, discovered);
            var timer = Stopwatch.StartNew();
            await ImportCacheAsync(options, claims, cancellation.Token);
            SaveResults(options, timer.Elapsed, "已完成本地缓存核验");
            if (options.CacheOnly) return 0;

            var repository = new LibraryRepository(Path.Combine(options.StateDirectory, ".history-source.db"));
            var downloader = new DownloadService(repository);
            downloader.SetSteamPath(options.SteamExe);
            var source = new SteamDesktopMetadataSource(downloader, options.SourceRoot);
            int consecutiveFailures = 0;
            while (true)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var candidates = HistoricalBuildCatalog.SelectVerificationCandidates(
                    HistoricalBuildCatalog.Load(options.CatalogPath), _ => 0);
                int before = CountVerified(options.CatalogPath);
                try
                {
                    await downloader.RecoverHistoricalSourceAsync(options.SourceRoot, cancellation.Token);
                    if (candidates.Count == 0) break;
                    Write("message", $"复用桌面 Steam 核对剩余 {candidates.Count} 个 Build。");
                    await HistoricalBuildVerifier.VerifyAsync(options.CatalogPath, candidates, source, cancellation.Token,
                        new ProgressSink(update =>
                        {
                            Write("progress", update.Message, update.Completed, update.Total);
                            if (update.Status is not null) SaveResults(options, timer.Elapsed, update.Message);
                        }), maximumConcurrency: 1);
                    cancellation.Token.ThrowIfCancellationRequested();
                }
                catch (IOException error)
                {
                    Write("warning", error.Message);
                }

                SaveResults(options, timer.Elapsed, "增量结果已保存");
                var remaining = HistoricalBuildCatalog.SelectVerificationCandidates(
                    HistoricalBuildCatalog.Load(options.CatalogPath), _ => 0);
                if (remaining.Count == 0 && !DownloadService.HasPendingHistoricalSource(options.SourceRoot))
                    break;
                consecutiveFailures = CountVerified(options.CatalogPath) > before ? 0 : consecutiveFailures + 1;
                if (consecutiveFailures >= 3)
                    throw new IOException("连续三次未取得新结果。已保存核实结果与恢复状态，重新运行脚本即可续跑。");
                int delay = 5 * (consecutiveFailures + 1);
                Write("message", $"等待 {delay} 秒后重试剩余版本。");
                await Task.Delay(TimeSpan.FromSeconds(delay), cancellation.Token);
            }
            exitCode = HistoricalBuildCatalog.Load(options.CatalogPath).All(
                candidate => candidate.Status == HistoricalBuildResolutionStatus.Verified) ? 0 : 2;
            SaveResults(options, timer.Elapsed, exitCode == 0 ? "历史目录全部核实完成" : "部分版本仍缺少可核实资料");
            return exitCode;
        }
        catch (OperationCanceledException)
        {
            Write("warning", "已停止，完成的结果已保存。下次运行会先恢复上次请求，再继续剩余版本。");
            return 130;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or InvalidOperationException or JsonException)
        {
            Write("warning", error.Message);
            return exitCode;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    internal static Dictionary<string, string> VerifiedVersions(IEnumerable<HistoricalBuildCandidate> candidates)
    {
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var candidate in candidates.Where(item => item.Status == HistoricalBuildResolutionStatus.Verified))
        {
            string key = Key(candidate);
            if (versions.TryGetValue(key, out string? previous) && previous != candidate.GameVersion)
                throw new InvalidDataException($"Build {candidate.BuildId} 的已核实版号冲突，分别为 {previous} 和 {candidate.GameVersion}。");
            versions[key] = candidate.GameVersion!;
        }
        return versions;
    }

    internal static async Task ImportCacheAsync(Options options, IReadOnlyDictionary<string, string> claims,
        CancellationToken token)
    {
        var candidates = HistoricalBuildCatalog.Load(options.CatalogPath).Where(candidate => options.CacheOnly
            || candidate.Status != HistoricalBuildResolutionStatus.Verified).ToArray();
        if (candidates.Length == 0) return;
        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false, MatchCasing = MatchCasing.CaseInsensitive
        };
        var roots = new[] { options.SourceRoot }.Concat(options.CacheRoots)
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).ToArray();
        string[] manifests = roots.SelectMany(root => Directory.EnumerateFiles(root, "*.manifest", enumeration))
            .Where(IsCompletedCache).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var manifestFiles = manifests.ToLookup(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        var yupFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string path in roots.SelectMany(root => Directory.EnumerateFiles(root, "warthunder.yup", enumeration))
            .Where(IsCompletedCache).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > 64L * 1024 * 1024) continue;
            await using var stream = File.OpenRead(path);
            string digest = Convert.ToHexString(await SHA1.HashDataAsync(stream, token));
            yupFiles.TryAdd(digest, path);
        }

        string steamRoot = Path.Combine(options.SourceRoot, "steam");
        int completed = 0, reused = 0;
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            bool program = ImportManifest(236394, candidate.ProgramManifest);
            bool resource = ImportManifest(236391, candidate.ResourceManifest);
            if (program && resource)
            {
                var build = new BuildSpec { Id = candidate.BuildId, ProgramManifest = candidate.ProgramManifest,
                    ResourceManifest = candidate.ResourceManifest };
                var package = HistoricalVersionMetadata.FindFile(steamRoot, build);
                if (package is { } matched)
                {
                    string manifestId = matched.Depot == 236394 ? build.ProgramManifest : build.ResourceManifest;
                    var manifest = DepotManifest.TryRead(steamRoot, matched.Depot, manifestId)!;
                    var expected = manifest.Files.Single(file => file.Path == matched.Path);
                    if (yupFiles.TryGetValue(Convert.ToHexString(expected.Sha1), out string? source)
                        && new FileInfo(source).Length == expected.Size)
                    {
                        string version = HistoricalVersionMetadata.ReadVersion(source);
                        if (claims.TryGetValue(Key(candidate), out string? claimed) && version != claimed)
                            throw new InvalidDataException($"Build {build.Id} 的缓存版号 {version} 与已核实记录 {claimed} 冲突。");
                        string target = DepotManifest.SafePath(options.SourceRoot, Path.Combine("yup", build.Id, "warthunder.yup"));
                        if (!await (expected with { Path = "warthunder.yup" }).MatchesAsync(Path.GetDirectoryName(target)!, token))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                            string temporary = target + ".tmp";
                            File.Copy(source, temporary, overwrite: true);
                            if (!await (expected with { Path = "warthunder.yup.tmp" }).MatchesAsync(Path.GetDirectoryName(target)!, token))
                                throw new IOException($"Build {build.Id} 缓存复制后的 SHA-1 校验失败。");
                            File.Move(temporary, target, overwrite: true);
                        }
                        HistoricalBuildCatalog.MergeAndSave(options.CatalogPath, [candidate with
                        {
                            GameVersion = version, Status = HistoricalBuildResolutionStatus.Verified,
                            Detail = "已复用缓存并校验两个 Steam Depot Manifest、YUP 大小、SHA-1 与版号。"
                        }]);
                        reused++;
                        Write("message", $"缓存已核实 Build {build.Id} / {version}。");
                    }
                }
            }
            Write("progress", $"本地缓存检查 {++completed}/{candidates.Length}，已匹配 {reused} 个 Build。", completed, candidates.Length);
        }

        bool ImportManifest(uint depot, string id)
        {
            string filename = $"{depot}_{id}.manifest";
            string target = DepotManifest.SafePath(steamRoot, Path.Combine("depotcache", filename));
            foreach (string path in manifestFiles[filename])
            {
                try
                {
                    if (new FileInfo(path).Length > 64 * 1024 * 1024) continue;
                    byte[] bytes = File.ReadAllBytes(path);
                    _ = DepotManifest.Parse(bytes, depot, ulong.Parse(id));
                    if (!Path.GetFullPath(path).Equals(target, StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.WriteAllBytes(target + ".tmp", bytes);
                        File.Move(target + ".tmp", target, overwrite: true);
                    }
                    return true;
                }
                catch (InvalidDataException error) { Write("warning", $"跳过无效缓存 {path}。{error.Message}"); }
            }
            return false;
        }
    }

    private static bool IsCompletedCache(string path) => !path.Split(Path.DirectorySeparatorChar,
        Path.AltDirectorySeparatorChar).Any(part => part.Equals(".steam-staging", StringComparison.OrdinalIgnoreCase)
            || part.Equals("incomplete", StringComparison.OrdinalIgnoreCase));

    private static string Key(HistoricalBuildCandidate candidate) =>
        string.Join('/', candidate.BuildId, candidate.ProgramManifest, candidate.ResourceManifest);

    private static int CountVerified(string path) => HistoricalBuildCatalog.Load(path)
        .Count(candidate => candidate.Status == HistoricalBuildResolutionStatus.Verified);

    private static void SaveResults(Options options, TimeSpan elapsed, string message)
    {
        var catalog = HistoricalBuildCatalog.Load(options.CatalogPath);
        foreach (string path in options.MirrorPaths)
            HistoricalBuildCatalog.MergeAndSave(path, catalog);
        var summary = new
        {
            updatedAt = DateTimeOffset.UtcNow, elapsedSeconds = Math.Round(elapsed.TotalSeconds, 2), message,
            total = catalog.Count, verified = catalog.Count(item => item.Status == HistoricalBuildResolutionStatus.Verified),
            versions = catalog.Where(item => item.Status == HistoricalBuildResolutionStatus.Verified)
                .Select(item => item.GameVersion).Distinct().Count(),
            remaining = catalog.Where(item => item.Status != HistoricalBuildResolutionStatus.Verified).ToArray()
        };
        string target = Path.Combine(options.StateDirectory, "result.json");
        File.WriteAllBytes(target + ".tmp", JsonSerializer.SerializeToUtf8Bytes(summary, JsonOptions));
        File.Move(target + ".tmp", target, overwrite: true);
        Write("message", $"{message.TrimEnd('。')}。目录共 {summary.total} 个 Build，已核实 {summary.verified} 个，剩余 {summary.remaining.Length} 个。");
    }

    private static void Write(string kind, string message, int completed = 0, int total = 0) =>
        Console.WriteLine(JsonSerializer.Serialize(new { kind, message, completed, total }));

    private sealed class ProgressSink(Action<HistoricalBuildVerificationProgress> report)
        : IProgress<HistoricalBuildVerificationProgress>
    {
        public void Report(HistoricalBuildVerificationProgress value) => report(value);
    }
}
