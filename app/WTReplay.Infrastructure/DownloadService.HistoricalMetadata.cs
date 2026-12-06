using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using WTReplay.Core;

namespace WTReplay.Infrastructure;

public sealed partial class DownloadService
{
    private const string HistoricalSourceRecoveryFile = ".historical-source-recovery.json";
    private const string PreviousSourceRecoveryFile = ".minimal-profile-source-recovery.json";

    public static bool HasPendingHistoricalSource(string root) =>
        File.Exists(Path.Combine(root, HistoricalSourceRecoveryFile))
        || File.Exists(Path.Combine(root, PreviousSourceRecoveryFile));

    public async Task RecoverHistoricalSourceAsync(string sourceRoot, CancellationToken cancellationToken = default)
    {
        string root = NormalizeRoot(sourceRoot);
        if (!HasPendingHistoricalSource(root)) return;
        var steam = FindSteam() ?? throw new IOException("找不到 Steam。");
        using var runnerLease = AcquireRunner() ?? throw new IOException("另一窗口正在处理下载。");
        using var steamLease = SteamTransferLease.TryAcquire(steam.Root)
            ?? throw new IOException("另一窗口正在使用此 Steam 下载目录。");
        await RecoverPendingHistoricalSource(steam, root, cancellationToken).ConfigureAwait(false);
    }

    public Task<string> EnsureHistoricalManifestAsync(BuildSpec build, uint depot, string sourceRoot,
        CancellationToken cancellationToken = default) => Task.Run(
            () => EnsureHistoricalManifest(build, depot, NormalizeRoot(sourceRoot), cancellationToken),
            cancellationToken);

    public Task<string> AcquireHistoricalFileAsync(BuildSpec build, uint depot, string filePath, string sourceRoot,
        CancellationToken cancellationToken = default) => Task.Run(
            () => AcquireHistoricalFile(build, depot, filePath, NormalizeRoot(sourceRoot), cancellationToken),
            cancellationToken);

    private async Task<string> EnsureHistoricalManifest(BuildSpec build, uint depot, string root,
        CancellationToken cancellationToken)
    {
        ValidateHistoricalSourceRequest(build, depot);
        PrepareHistoricalSourceDirectories(root);
        var steam = FindSteam() ?? throw new IOException("找不到 Steam。");
        using var runnerLease = AcquireRunner() ?? throw new IOException("另一窗口正在处理下载。");
        using var steamLease = SteamTransferLease.TryAcquire(steam.Root)
            ?? throw new IOException("另一窗口正在使用此 Steam 下载目录。");
        await RecoverPendingHistoricalSource(steam, root, cancellationToken);

        string manifestId = ManifestId(build, depot);
        string sourceSteamRoot = SourceSteamRoot(root);
        if (DepotManifest.TryRead(sourceSteamRoot, depot, manifestId) is not null)
            return $"已复用 Build {build.Id} 的 Depot {depot} Manifest。";

        string? cachedPath = FindCachedManifestPath(steam.Root, depot, manifestId);
        if (cachedPath is not null)
        {
            PersistManifest(steam.Root, sourceSteamRoot, depot, manifestId);
            return $"已从 Steam 缓存导入 Build {build.Id} 的 Depot {depot} Manifest。";
        }

        string filter = depot == ProgramDepot ? "wt_firewall.vdf" : "warthunder.yup";
        return await DownloadHistoricalSource(steam, build, depot, filter, requireFile: false, root,
            cancellationToken);
    }

    private async Task<string> AcquireHistoricalFile(BuildSpec build, uint depot, string filePath, string root,
        CancellationToken cancellationToken)
    {
        ValidateHistoricalSourceRequest(build, depot);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        PrepareHistoricalSourceDirectories(root);
        var steam = FindSteam() ?? throw new IOException("找不到 Steam。");
        using var runnerLease = AcquireRunner() ?? throw new IOException("另一窗口正在处理下载。");
        using var steamLease = SteamTransferLease.TryAcquire(steam.Root)
            ?? throw new IOException("另一窗口正在使用此 Steam 下载目录。");
        await RecoverPendingHistoricalSource(steam, root, cancellationToken);

        string manifestId = ManifestId(build, depot);
        DepotManifest manifest = DepotManifest.TryRead(SourceSteamRoot(root), depot, manifestId)
            ?? throw new IOException($"缺少 Build {build.Id} 的 Depot {depot} Manifest。");
        DepotFile expected = manifest.Files.SingleOrDefault(file => file.Path.Equals(filePath, StringComparison.OrdinalIgnoreCase))
            ?? throw new IOException($"Build {build.Id} 的 Depot {depot} Manifest 不含文件 {filePath}。");
        if (!Path.GetFileName(expected.Path).Equals("warthunder.yup", StringComparison.OrdinalIgnoreCase))
            throw new IOException("历史版本核对需要与该 Build 的 Steam Manifest 精确匹配的 warthunder.yup。");

        string target = PackageFilePath(root, build);
        if (await (expected with { Path = "warthunder.yup" })
            .MatchesAsync(Path.GetDirectoryName(target)!, cancellationToken))
            return $"已复用 Build {build.Id} 的 warthunder.yup。";

        return await DownloadHistoricalSource(steam, build, depot, expected.Path, requireFile: true, root,
            cancellationToken);
    }

    private async Task<string> DownloadHistoricalSource(SteamInstallation steam, BuildSpec build, uint depot,
        string filter, bool requireFile, string root, CancellationToken cancellationToken)
    {
        string sourceSteamRoot = SourceSteamRoot(root);
        string recoveryPath = DepotManifest.SafePath(root, HistoricalSourceRecoveryFile);
        HistoricalSourceRecovery? recovered = await RecoverPendingHistoricalSource(steam, root,
            cancellationToken);
        bool sameManifest = recovered is not null && recovered.BuildId == build.Id && recovered.Depot == depot
            && recovered.Manifest == ManifestId(build, depot);
        if (!requireFile && sameManifest
            && DepotManifest.TryRead(sourceSteamRoot, depot, ManifestId(build, depot)) is not null)
            return $"已恢复 Build {build.Id} 的 Depot {depot} Manifest 请求。";
        if (requireFile && recovered is { RequireFile: true } && sameManifest
            && recovered.Filter.Equals(filter, StringComparison.OrdinalIgnoreCase)
            && await HasMatchingHistoricalFile(root, depot, recovered.Manifest, filter, build, cancellationToken))
            return $"已恢复 Build {build.Id} 的 warthunder.yup 下载。";

        string? cachedManifest = FindCachedManifestPath(steam.Root, depot, ManifestId(build, depot));
        if (!requireFile && cachedManifest is not null)
        {
            PersistManifest(steam.Root, sourceSteamRoot, depot, ManifestId(build, depot));
            return $"已从 Steam 缓存导入 Build {build.Id} 的 Depot {depot} Manifest。";
        }

        if (!steam.HasSignedInUser())
            throw new IOException("Steam 登录会话未确认。请保持平时使用的 Steam 桌面客户端运行并登录后重试。");
        if (steam.GetDownloadFailure() is { } failure) throw failure;
        if (HasOpenConsoleTransfer(steam))
            throw new IOException("Steam 正在处理其他历史下载。请等待该下载完成后重试。");
        if (repository.ReadQueue().Any(item => item.Checkpoint.Pending is not null))
            throw new IOException("正在等待先前下载对账，请先恢复该任务。");
        if ((await ReadFilter(steam, cancellationToken)).Length != 0)
            throw new IOException("Steam 已设置文件筛选器。请在其恢复为空后重试。");
        if (HasOpenConsoleTransfer(steam))
            throw new IOException("Steam 正在处理其他历史下载。请等待该下载完成后重试。");

        string target = SteamStage(root);
        Directory.CreateDirectory(target);
        EnsureOwnedDirectory(root, target);
        if (Directory.EnumerateFileSystemEntries(target).Any())
            throw new IOException($"Steam 历史资料暂存目录不为空，已保留现有内容：{target}");

        var currentOutput = new DirectoryInfo(steam.Output);
        if (currentOutput.Exists && currentOutput.LinkTarget is null)
            throw new IOException("Steam 输出当前是实际目录。为避免影响用户下载，此次历史资料获取已停止。");
        string? original = steam.ReadOutputTarget();
        string? backup = original is null ? null : steam.Output + ".wtreplay-probe-" + Guid.NewGuid().ToString("N");
        EnsureLinkArguments(steam.Output, target);
        Directory.CreateDirectory(Path.GetDirectoryName(steam.Output)!);
        var session = steam.CurrentSession() ?? throw new IOException("Steam 下载前会话已断开。");
        var state = new HistoricalSourceRecovery(steam.Output, original, backup, session, steam.Exe,
            root, build.Id, build.GameVersion, depot, ManifestId(build, depot), filter, requireFile,
            null, null, false);
        SaveHistoricalSourceRecovery(recoveryPath, state);

        try
        {
            if (backup is not null) Directory.Move(steam.Output, backup);
            CreateStagingLink(steam, target);
            state = state with { RestoreFilter = true };
            SaveHistoricalSourceRecovery(recoveryPath, state);
            await SetFilter(steam, filter, cancellationToken);
            state = state with
            {
                Position = SteamConsole.Capture(steam.ConsoleLog),
                SentAt = DateTimeOffset.Now
            };
            SaveHistoricalSourceRecovery(recoveryPath, state);
            steam.Send("+download_depot", "236390", depot.ToString(CultureInfo.InvariantCulture), state.Manifest);
        }
        catch (Exception error) when (IsOperational(error))
        {
            if (state.Position is null)
                await RestoreHistoricalSourceLayout(steam, root, recoveryPath, state, CancellationToken.None);
            throw;
        }

        await CompleteHistoricalSource(steam, root, recoveryPath, state, cancellationToken);
        return $"已取得 Build {build.Id} 的 Depot {depot} Manifest{(requireFile ? " 与 warthunder.yup" : "")}。";
    }

    private async Task<HistoricalSourceRecovery?> RecoverPendingHistoricalSource(SteamInstallation steam,
        string root, CancellationToken cancellationToken)
    {
        string recoveryPath = DepotManifest.SafePath(root, HistoricalSourceRecoveryFile);
        string previousPath = DepotManifest.SafePath(root, PreviousSourceRecoveryFile);
        if (File.Exists(previousPath))
        {
            if (File.Exists(recoveryPath))
                throw new IOException("发现两份 Steam 历史资料恢复记录，请先核对暂存目录。");
            recoveryPath = previousPath;
        }
        if (!File.Exists(recoveryPath)) return null;
        var saved = JsonSerializer.Deserialize<HistoricalSourceRecovery>(File.ReadAllText(recoveryPath))
            ?? throw new IOException("历史客户端资料获取恢复记录无效。");
        ValidateHistoricalSourceRecovery(steam, root, saved);
        await CompleteHistoricalSource(steam, root, recoveryPath, saved, cancellationToken);
        return saved;
    }

    private async Task CompleteHistoricalSource(SteamInstallation steam, string root, string recoveryPath,
        HistoricalSourceRecovery state, CancellationToken cancellationToken)
    {
        string target = SteamStage(root);
        if (state.Position is null || state.SentAt is null)
        {
            await RestoreHistoricalSourceLayout(steam, root, recoveryPath, state, CancellationToken.None);
            throw new IOException("已恢复未提交的历史资料请求。重新运行生成命令即可继续。");
        }

        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromMinutes(10))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lines = SteamConsole.ReadSince(steam.ConsoleLog, state.Position, state.SentAt.Value).ToArray();
            var result = SteamConsole.Observe(lines, state.Depot, state.Manifest, exclusiveRequest: true);
            bool activeTransfer = HasOpenConsoleTransfer(steam);
            if (!activeTransfer && result.Output is string output)
            {
                string expectedOutput = Path.Combine(steam.Output, $"depot_{state.Depot}");
                string isolatedOutput = Path.Combine(target, $"depot_{state.Depot}");
                if (!SteamInstallation.SamePath(output, expectedOutput) && !SteamInstallation.SamePath(output, isolatedOutput))
                    throw new IOException("Steam 报告的历史资料输出目录与本次隔离暂存位置不一致，恢复记录已保留。");
                if (await IsHistoricalSourceOutputValid(steam, root, state, cancellationToken))
                {
                    await FinalizeHistoricalSource(steam, root, recoveryPath, state);
                    return;
                }
                await ArchiveFailedHistoricalSource(steam, root, recoveryPath, state, cancellationToken);
                throw new IOException("Steam 已报告下载完成，但暂存文件与目标 Build Manifest 不匹配。" );
            }
            if (!activeTransfer && result.Error is not null)
            {
                await ArchiveFailedHistoricalSource(steam, root, recoveryPath, state, cancellationToken);
                throw steam.GetDownloadFailure() ?? new IOException(result.Error);
            }
            if (!steam.IsRunningSession(state.Session) && !activeTransfer)
            {
                if (await IsHistoricalSourceOutputValid(steam, root, state, cancellationToken))
                {
                    await FinalizeHistoricalSource(steam, root, recoveryPath, state);
                    return;
                }
                await ArchiveFailedHistoricalSource(steam, root, recoveryPath, state, cancellationToken);
                throw new IOException("Steam 下载进程已结束，但未取得符合该 Build Manifest 的资料文件。原暂存联接已恢复，可重试此 Build。");
            }
            await Task.Delay(500, cancellationToken);
        }

        throw new IOException($"Steam 超过 10 分钟仍未确认 Build {state.BuildId} 的历史资料下载结束。恢复记录与隔离暂存保留在 {recoveryPath}。");
    }

    private async Task<bool> IsHistoricalSourceOutputValid(SteamInstallation steam, string root,
        HistoricalSourceRecovery state, CancellationToken cancellationToken)
    {
        string output = DepotManifest.SafePath(SteamStage(root), $"depot_{state.Depot}");
        if (!Directory.Exists(output)) return !state.RequireFile;
        var files = new List<string>();
        var directories = new Stack<string>();
        directories.Push(output);
        while (directories.TryPop(out string? directory))
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
                if ((attributes & FileAttributes.Directory) != 0) directories.Push(entry);
                else files.Add(entry);
            }
        }

        DepotManifest? manifest = DepotManifest.TryRead(steam.Root, state.Depot, state.Manifest);
        if (manifest is null) return false;
        DepotFile? expected = manifest.Files.SingleOrDefault(file =>
            file.Path.Equals(state.Filter, StringComparison.OrdinalIgnoreCase));
        if (files.Count == 0) return !state.RequireFile;
        if (files.Count != 1 || expected is null || !Path.GetFileName(files[0]).Equals(
            Path.GetFileName(expected.Path), StringComparison.OrdinalIgnoreCase))
            return false;

        string relative = Path.GetRelativePath(output, files[0]);
        if (!relative.Replace(Path.DirectorySeparatorChar, '/').Equals(expected.Path.Replace('\\', '/'),
            StringComparison.OrdinalIgnoreCase))
            return false;
        return await expected.MatchesAsync(Path.GetDirectoryName(files[0])!, cancellationToken);
    }

    private async Task FinalizeHistoricalSource(SteamInstallation steam, string root, string recoveryPath,
        HistoricalSourceRecovery state)
    {
        await RestoreHistoricalSourceLayout(steam, root, recoveryPath, state, CancellationToken.None,
            deleteRecovery: false);
        PersistManifest(steam.Root, SourceSteamRoot(root), state.Depot, state.Manifest);

        string stagedDepot = DepotManifest.SafePath(SteamStage(root), $"depot_{state.Depot}");
        bool isPackageManifestFile = Path.GetFileName(state.Filter)
            .Equals("warthunder.yup", StringComparison.OrdinalIgnoreCase);
        bool packageFileSaved = false;
        if (state.RequireFile || isPackageManifestFile)
        {
            packageFileSaved = await PersistHistoricalVersionFile(root, stagedDepot, state);
        }
        if (state.RequireFile && !packageFileSaved)
            throw new IOException("Steam 下载结束后缺少与目标 Build Manifest 匹配的 warthunder.yup。");

        if (Directory.Exists(stagedDepot))
            Directory.Delete(stagedDepot, recursive: true);
        File.Delete(recoveryPath);
    }

    private static async Task<bool> PersistHistoricalVersionFile(string root, string stagedDepot,
        HistoricalSourceRecovery state)
    {
        if (!Directory.Exists(stagedDepot)) return false;
        string stagedFile = DepotManifest.SafePath(stagedDepot,
            state.Filter.Replace('\\', Path.DirectorySeparatorChar));
        if (!File.Exists(stagedFile)) return false;

        DepotManifest manifest = DepotManifest.TryRead(SourceSteamRoot(root), state.Depot, state.Manifest)
            ?? throw new IOException("Steam 历史资料缓存中缺少目标 Depot Manifest。");
        DepotFile expected = manifest.Files.SingleOrDefault(file => file.Path.Equals(state.Filter,
            StringComparison.OrdinalIgnoreCase)) ?? throw new IOException("Steam Depot Manifest 中缺少待校验的 warthunder.yup。");
        string target = DepotManifest.SafePath(SourceYupRoot(root),
            Path.Combine(state.BuildId, "warthunder.yup"));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(stagedFile, target, overwrite: true);
        if (!await (expected with { Path = "warthunder.yup" })
            .MatchesAsync(Path.GetDirectoryName(target)!, CancellationToken.None))
            throw new IOException("warthunder.yup 写入源资料目录后校验失败。");
        return true;
    }

    private async Task ArchiveFailedHistoricalSource(SteamInstallation steam, string root, string recoveryPath,
        HistoricalSourceRecovery state, CancellationToken cancellationToken)
    {
        await RestoreHistoricalSourceLayout(steam, root, recoveryPath, state, CancellationToken.None,
            deleteRecovery: false);
        string stagedDepot = DepotManifest.SafePath(SteamStage(root), $"depot_{state.Depot}");
        if (Directory.Exists(stagedDepot) && Directory.EnumerateFileSystemEntries(stagedDepot).Any())
        {
            string archive = DepotManifest.SafePath(root,
                Path.Combine("incomplete", $"{state.BuildId}-{state.Depot}-{Guid.NewGuid():N}"));
            Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
            Directory.Move(stagedDepot, archive);
        }
        else if (Directory.Exists(stagedDepot))
            Directory.Delete(stagedDepot);
        if (DepotManifest.TryRead(steam.Root, state.Depot, state.Manifest) is not null)
            PersistManifest(steam.Root, SourceSteamRoot(root), state.Depot, state.Manifest);
        File.Delete(recoveryPath);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task RestoreHistoricalSourceLayout(SteamInstallation steam, string root, string recoveryPath,
        HistoricalSourceRecovery state, CancellationToken cancellationToken, bool deleteRecovery = true)
    {
        if (state.RestoreFilter && !steam.HasRunningDesktop())
            throw new IOException($"请重新打开 Steam 以恢复历史资料筛选器。恢复记录仍保存在 {recoveryPath}。");
        if (state.RestoreFilter)
            await RestoreFilter(steam, state.Filter, cancellationToken);
        string? current = steam.ReadOutputTarget();
        bool alreadyRestored = current is not null && state.Original is not null
            && SteamInstallation.SamePath(current, state.Original);
        if (!alreadyRestored && current is not null)
        {
            if (!SteamInstallation.SamePath(current, SteamStage(root)) || new DirectoryInfo(steam.Output).LinkTarget is null)
                throw new IOException("Steam 暂存联接在历史资料获取期间被更改，恢复记录已保留。");
            Directory.Delete(steam.Output);
        }
        if (!alreadyRestored && state.Backup is not null)
        {
            Directory.Move(state.Backup, steam.Output);
            if (steam.ReadOutputTarget() is not string restored || !SteamInstallation.SamePath(restored, state.Original!))
                throw new IOException("未能核对恢复后的 Steam 暂存联接，恢复记录已保留。");
        }
        if (deleteRecovery) File.Delete(recoveryPath);
    }

    private static void ValidateHistoricalSourceRequest(BuildSpec build, uint depot)
    {
        if (depot is not (ProgramDepot or ResourceDepot) || !ValidId(build.Id) || !ValidId(build.ProgramManifest)
            || !ValidId(build.ResourceManifest)
            || (build.GameVersion.Length > 0 && !Version.TryParse(build.GameVersion, out _)))
            throw new InvalidDataException("历史资料请求未绑定到有效的游戏 Build 和 Depot Manifest。");
    }

    private static void PrepareHistoricalSourceDirectories(string root)
    {
        Directory.CreateDirectory(root);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("历史资料获取目录不能是目录联接或符号链接。");
        Directory.CreateDirectory(SourceSteamRoot(root));
        Directory.CreateDirectory(SourceYupRoot(root));
        if ((File.GetAttributes(SourceSteamRoot(root)) & FileAttributes.ReparsePoint) != 0
            || (File.GetAttributes(SourceYupRoot(root)) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("历史资料子目录不能是目录联接或符号链接。");
    }

    private static void SaveHistoricalSourceRecovery(string path, HistoricalSourceRecovery state)
    {
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(state));
        File.Move(temporary, path, overwrite: true);
    }

    private static void ValidateHistoricalSourceRecovery(SteamInstallation steam, string root,
        HistoricalSourceRecovery state)
    {
        if (!SteamInstallation.SamePath(state.Output, steam.Output)
            || !SteamInstallation.SamePath(state.SourceRoot, root)
            || !SteamInstallation.SamePath(state.SteamExePath, steam.Exe)
            || (state.Original is null) != (state.Backup is null)
            || (state.Backup is not null && !IsStagingBackupName(steam.Output, state.Backup, ".wtreplay-probe-"))
            || state.Depot is not (ProgramDepot or ResourceDepot) || !ValidId(state.BuildId)
            || !ValidId(state.Manifest) || string.IsNullOrWhiteSpace(state.Filter))
            throw new IOException("历史资料获取恢复记录与当前 Steam、Build 或暂存目录不匹配。");
    }

    private static string SourceSteamRoot(string root) => DepotManifest.SafePath(root, "steam");
    private static string SourceYupRoot(string root) => DepotManifest.SafePath(root, "yup");
    private static string PackageFilePath(string root, BuildSpec build) => DepotManifest.SafePath(
        SourceYupRoot(root), Path.Combine(build.Id, "warthunder.yup"));

    private static string ManifestId(BuildSpec build, uint depot) => depot == ProgramDepot
        ? build.ProgramManifest : build.ResourceManifest;

    private static string ManifestPath(string steamRoot, uint depot, string manifest) =>
        DepotManifest.SafePath(steamRoot, Path.Combine("depotcache", $"{depot}_{manifest}.manifest"));

    private static string? FindCachedManifestPath(string steamRoot, uint depot, string manifest)
    {
        foreach (string cache in new[] { "depotcache", Path.Combine("steamapps", "depotcache") })
        {
            string path = Path.Combine(steamRoot, cache, $"{depot}_{manifest}.manifest");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    internal static async Task<bool> HasMatchingHistoricalFile(string root, uint depot, string manifestId,
        string path, BuildSpec build, CancellationToken cancellationToken)
    {
        DepotManifest? manifest = DepotManifest.TryRead(SourceSteamRoot(root), depot, manifestId);
        DepotFile? expected = manifest?.Files.SingleOrDefault(file => file.Path.Equals(path,
            StringComparison.OrdinalIgnoreCase));
        if (expected is null || !Path.GetFileName(path).Equals("warthunder.yup", StringComparison.OrdinalIgnoreCase))
            return false;
        string target = PackageFilePath(root, build);
        return await (expected with { Path = "warthunder.yup" })
            .MatchesAsync(Path.GetDirectoryName(target)!, cancellationToken);
    }

    private static void PersistManifest(string steamRoot, string sourceRoot, uint depot, string manifest)
    {
        if (DepotManifest.TryRead(steamRoot, depot, manifest) is null)
            throw new IOException($"Steam 缓存没有 Build Manifest：{depot} / {manifest}。");
        string source = FindCachedManifestPath(steamRoot, depot, manifest)
            ?? throw new IOException($"找不到 Steam 下载的 Build Manifest：{depot} / {manifest}。");
        string target = ManifestPath(sourceRoot, depot, manifest);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target, overwrite: true);
        if (DepotManifest.TryRead(sourceRoot, depot, manifest) is null)
            throw new IOException("导入项目资料目录后的 Depot Manifest 校验失败。");
    }

}

internal sealed record HistoricalSourceRecovery(string Output, string? Original, string? Backup,
    SteamSession Session, string SteamExePath, string SourceRoot, string BuildId, string GameVersion,
    uint Depot, string Manifest, string Filter, bool RequireFile, LogPosition? Position,
    DateTimeOffset? SentAt, bool RestoreFilter);
