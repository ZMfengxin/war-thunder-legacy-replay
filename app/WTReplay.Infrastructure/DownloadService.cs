using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WTReplay.Core;

namespace WTReplay.Infrastructure;

public sealed partial class DownloadService(LibraryRepository repository)
{
    public const string SteamLoginRequiredMessage = "请在 Steam 桌面客户端完成登录，然后继续准备。";
    private const uint ProgramDepot = 236394;
    private const uint ResourceDepot = 236391;
    private const long GiB = 1024L * 1024 * 1024;
    private const string StagingChangeKey = "steamStagingChange";
    private readonly object runnerGate = new();
    private readonly string queueControlMutex = (OperatingSystem.IsWindows() ? @"Global\" : "") + "WTReplay-Queue-" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(repository.DatabasePath.ToUpperInvariant())));
    private readonly CancellationTokenSource exiting = new();
    private Task runner = Task.CompletedTask;

    public event Action<DownloadJob>? JobChanged;

    public SteamPreflight CheckSteam(string storageRoot, BuildSpec? build = null)
        => CheckSteam(storageRoot, build, requireSession: true, completedBytes: 0);

    public IReadOnlyList<HistoricalBuildCandidate> DiscoverHistoricalBuilds(string catalogPath,
        IEnumerable<HistoricalBuildCandidate>? maintainedCandidates = null)
        => DiscoverHistoricalBuildsDetailed(catalogPath, maintainedCandidates).Candidates;

    public HistoricalBuildDiscoveryResult DiscoverHistoricalBuildsDetailed(string catalogPath,
        IEnumerable<HistoricalBuildCandidate>? maintainedCandidates = null)
    {
        var steam = FindSteam() ?? throw new IOException("找不到本机 Steam，无法读取历史更新日志。");
        var scan = SteamHistoryBuildCatalog.ScanDetailed(steam.Root);
        var merged = HistoricalBuildCatalog.MergeAndSave(catalogPath,
            (maintainedCandidates ?? []).Concat(scan.Candidates));
        return new HistoricalBuildDiscoveryResult(merged, scan.Candidates.Count, scan.ScannedFiles, scan.Warnings);
    }

    public void SetSteamPath(string path)
    {
        if (!File.Exists(path) || !Path.GetFileName(path).Equals("steam.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择 Steam 安装目录中的 steam.exe。");

        string fullPath = Path.GetFullPath(path);
        using var lease = AcquireRunner();
        if (lease is null)
            throw new IOException("下载队列正在核对 Steam，请稍后再更换 Steam 程序。");

        ControlQueue(() =>
        {
            var transferPaths = repository.ReadQueue()
                .Where(item => item.Checkpoint.Pending?.SteamExePath is not null)
                .Select(item => item.Checkpoint.Pending!.SteamExePath!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (transferPaths.Any(original => !SteamInstallation.SamePath(original, fullPath)))
                throw new IOException("仍有下载绑定到其他 Steam 安装。请先用原 Steam 客户端核对该下载，再切换程序。");

            repository.SetSetting("steamExePath", fullPath);
        });
    }

    private SteamPreflight CheckSteam(string storageRoot, BuildSpec? build, bool requireSession, long completedBytes)
    {
        try
        {
            storageRoot = NormalizeRoot(storageRoot);
            var steam = FindSteam();
            if (steam is null)
                return Result(SteamSetupAction.LocateSteam, "找不到 Steam 桌面客户端。请在设置中选择正确的 steam.exe。");
            string proposed = SteamStage(storageRoot);
            string? current = steam.ReadOutputTarget();
            SteamPreflight result = new()
            {
                SteamExePath = steam.Exe, SteamOutputPath = steam.Output,
                CurrentOutputTarget = current, ProposedOutputTarget = proposed
            };
            if (IsProbeStaging(current))
                return result with { State = SteamPreflightState.Blocked, SetupAction = SteamSetupAction.ConfigureStaging,
                    Message = "Steam 正在等待恢复临时探针。请先用原探针资料库核对并恢复。" };
            if (ReadStagingChange() is StagingChange change)
                return result with { State = SteamPreflightState.NeedsSetup, SetupAction = SteamSetupAction.ConfigureStaging,
                    ProposedOutputTarget = change.Target, Message = "上次 Steam 暂存目录设置尚未登记，请先继续核对该设置。" };
            if (current is null || !SteamInstallation.SamePath(current, proposed))
            {
                if (Directory.Exists(steam.Output) && new DirectoryInfo(steam.Output).LinkTarget is null
                    && Directory.EnumerateFileSystemEntries(steam.Output).Any())
                    return result with { State = SteamPreflightState.Blocked, SetupAction = SteamSetupAction.ConfigureStaging,
                        Message = "Steam 的当前输出目录含有文件。请先等待 Steam 下载结束，并将这些文件备份到另一目录。" };
                if (current is not null && SteamInstallation.SamePath(current, steam.Output) && !Directory.Exists(current))
                    return result with { State = SteamPreflightState.Blocked, SetupAction = SteamSetupAction.ConfigureStaging,
                        Message = "Steam 的输出目录无法读取。" };
                return result with { State = SteamPreflightState.NeedsSetup, SetupAction = SteamSetupAction.ConfigureStaging,
                    Message = "需要把 Steam 的历史下载目录关联到本资料库。现有目录或联接会以备份名保留。" };
            }
            if (!Directory.Exists(proposed))
                return result with { State = SteamPreflightState.NeedsSetup, SetupAction = SteamSetupAction.ConfigureStaging,
                    Message = "Steam 暂存位置不存在或无法访问。请检查所在磁盘，再配置下载暂存。" };
            EnsureOwnedDirectory(storageRoot, proposed);
            if (requireSession && !steam.HasSignedInUser())
                return steam.HasRunningDesktop()
                    ? result with { State = SteamPreflightState.NeedsSetup, SetupAction = SteamSetupAction.SignIn,
                        Message = "Steam 正在运行，尚未确认登录。请在 Steam 桌面客户端完成登录后再检查。" }
                    : result with { State = SteamPreflightState.NeedsSetup, SetupAction = SteamSetupAction.StartSteam,
                        Message = "Steam 尚未运行。请打开 Steam 并完成登录。" };
            if (requireSession && steam.GetDownloadFailure() is { } failure)
                return result with { State = SteamPreflightState.NeedsSetup, SetupAction = SteamSetupAction.RestartSteam,
                    Message = failure.Message };
            var drive = new DriveInfo(Path.GetPathRoot(proposed)!);
            long available = drive.AvailableFreeSpace;
            if (build is null)
                return result with { State = SteamPreflightState.Ready, AvailableBytes = available,
                    Message = requireSession ? "Steam 桌面会话已登录。点击检查可核对后台是否响应。" : "Steam 下载暂存已关联到当前资料库。" };
            ValidateBuild(build);
            var manifests = ReadManifests(steam, build);
            long? needed = RequiredBytes(manifests, build) is long total ? RemainingBytes(total, completedBytes) : null;
            if (needed is null)
                return result with { State = SteamPreflightState.NeedsSetup, SetupAction = SteamSetupAction.UnknownSize,
                    AvailableBytes = available, Message = "本机还没有该构建的清单。应用会先让 Steam 获取清单，再计算完整下载所需空间。" };
            if (available < needed)
                return result with { State = SteamPreflightState.Blocked, SetupAction = SteamSetupAction.AdjustStorage,
                    AvailableBytes = available, RequiredBytes = needed, Message = $"当前可用 {FormatGiB(available)}，准备过程预计需要 {FormatGiB(needed.Value)}。" };
            return result with { State = SteamPreflightState.Ready, AvailableBytes = available, RequiredBytes = needed,
                Message = "Steam 会话、暂存位置和可用空间已检查。" };
        }
        catch (Exception error) when (IsOperational(error))
        {
            return Result(SteamSetupAction.AdjustStorage, error.Message, SteamPreflightState.Blocked);
        }
    }

    public SteamPreflight ConfigureStaging(string storageRoot)
    {
        storageRoot = NormalizeRoot(storageRoot);
        var check = CheckSteam(storageRoot, null, requireSession: false, completedBytes: 0);
        if (check.State == SteamPreflightState.Ready || check.State == SteamPreflightState.Blocked
            || check.SetupAction != SteamSetupAction.ConfigureStaging)
            return check;
        using var lease = AcquireRunner();
        if (lease is null)
            return check with { State = SteamPreflightState.Blocked, Message = "另一窗口正在处理下载，请稍后再试。" };
        try
        {
            var steam = FindSteam() ?? throw new IOException("找不到 Steam。");
            using var steamLease = SteamTransferLease.TryAcquire(steam.Root);
            if (steamLease is null) throw new IOException("另一窗口正在使用此 Steam 下载目录。");
            if (repository.ReadQueue().Any(item => item.Checkpoint.Pending is not null)
                || (steam.HasRunningDesktop() && HasOpenConsoleTransfer(steam)))
                throw new IOException("Steam 仍有等待完成的历史下载。请先确认该下载已经结束，再设置暂存目录。");
            if (ReadStagingChange() is StagingChange pending)
            {
                RecoverStagingChange(steam, pending);
                return CheckSteam(storageRoot, null, requireSession: false, completedBytes: 0);
            }
            string target = SteamStage(storageRoot);
            Directory.CreateDirectory(target);
            EnsureOwnedDirectory(storageRoot, target);
            string? existing = steam.ReadOutputTarget();
            if (existing is not null && SteamInstallation.SamePath(existing, target))
                return CheckSteam(storageRoot, null, requireSession: false, completedBytes: 0);
            if (Directory.EnumerateFileSystemEntries(target).Any())
                throw new IOException("本资料库的 Steam 暂存目录已有未认领文件。请先备份这些文件，再重试。");
            EnsureLinkArguments(steam.Output, target);
            Directory.CreateDirectory(Path.GetDirectoryName(steam.Output)!);
            string? backup = null;
            if (existing is not null)
            {
                var current = new DirectoryInfo(steam.Output);
                if (current.LinkTarget is null && Directory.EnumerateFileSystemEntries(steam.Output).Any())
                    throw new IOException("Steam 输出目录刚刚出现文件，设置已停止。");
                backup = steam.Output + ".wtreplay-backup-" + Guid.NewGuid().ToString("N");
            }
            repository.SetSetting(StagingChangeKey, JsonSerializer.Serialize(new StagingChange(steam.Output, target, existing, backup)));
            RecoverStagingChange(steam, ReadStagingChange()!);
            return CheckSteam(storageRoot, null, requireSession: false, completedBytes: 0);
        }
        catch (Exception error) when (IsOperational(error))
        {
            return check with { State = SteamPreflightState.Blocked, Message = error.Message };
        }
    }

    private StagingChange? ReadStagingChange() => repository.GetSetting(StagingChangeKey) is string json
        ? JsonSerializer.Deserialize<StagingChange>(json) : null;

    private void RecoverStagingChange(SteamInstallation steam, StagingChange change)
    {
        if (!SteamInstallation.SamePath(change.Output, steam.Output) || !Path.IsPathFullyQualified(change.Target)
            || !Path.GetFileName(change.Target).Equals(".steam-staging", StringComparison.OrdinalIgnoreCase)
            || (change.Original is null) != (change.Backup is null)
            || (change.Backup is not null && !IsStagingBackupName(steam.Output, change.Backup, ".wtreplay-backup-")))
            throw new IOException("Steam 暂存恢复记录与当前安装不匹配。");
        string target = change.Target;
        EnsureLinkArguments(steam.Output, target);
        EnsureOwnedDirectory(Path.GetDirectoryName(target)!, target);
        string? current = steam.ReadOutputTarget();
        if (current is null || !SteamInstallation.SamePath(current, target))
        {
            if (current is not null)
            {
                if (change.Original is null || !SteamInstallation.SamePath(current, change.Original))
                    throw new IOException("Steam 暂存目录已被其他操作更改，已保留恢复记录。");
                if (new DirectoryInfo(steam.Output).LinkTarget is null && Directory.EnumerateFileSystemEntries(steam.Output).Any())
                    throw new IOException("Steam 输出目录中出现文件，已保留恢复记录。");
                Directory.Move(steam.Output, change.Backup!);
            }
            EnsureStagingBackup(change);

            try { CreateStagingLink(steam, target); }
            catch
            {
                if (change.Backup is not null && steam.ReadOutputTarget() is null)
                    Directory.Move(change.Backup, steam.Output);
                throw;
            }
        }
        else
            EnsureStagingBackup(change);
        if (change.Backup is not null)
            repository.SetSetting("steamStagingBackup", change.Backup);
        repository.SetSetting(StagingChangeKey, null);
    }

    private static void EnsureStagingBackup(StagingChange change)
    {
        if (change.Backup is null) return;
        var directory = new DirectoryInfo(change.Backup);
        bool expected = SteamInstallation.SamePath(change.Output, change.Original!)
            ? directory.Exists && directory.LinkTarget is null
            : directory.LinkTarget is not null && directory.ResolveLinkTarget(true)?.FullName is string target
                && SteamInstallation.SamePath(target, change.Original!);
        if (!expected)
            throw new IOException("Steam 暂存目录备份缺失或已变化，已保留恢复记录。");
    }

    private static bool IsStagingBackupName(string output, string backup, string suffix)
    {
        string prefix = output + suffix;
        return backup.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(backup[prefix.Length..], "N", out _);
    }

    public Task<SteamPreflight> VerifyBridgeAsync(string storageRoot, CancellationToken ct = default) => Task.Run(async () =>
    {
        var check = CheckSteam(storageRoot);
        if (check.State != SteamPreflightState.Ready || check.SteamExePath is not string exe)
            return check;

        var steam = new SteamInstallation(exe, Path.GetDirectoryName(exe)!);
        string? failure = null;
        var action = SteamSetupAction.VerifyBridge;
        SteamSession? session = null;
        try
        {
            // The console is shared by all downloads, even when they use different local libraries.
            using var steamLease = SteamTransferLease.TryAcquire(steam.Root);
            if (steamLease is null)
                return check with { State = SteamPreflightState.NeedsSetup, SetupAction = SteamSetupAction.SteamBusy,
                    Message = "Steam 正在处理历史下载或版本核对。当前步骤结束后可再次检查。" };
            session = steam.CurrentSession();
            _ = await ReadFilter(steam, ct);
        }
        catch (Exception error) when (IsOperational(error))
        {
            failure = error.Message;
            if (error is SteamBackgroundUnavailableException && !File.Exists(steam.BackgroundSetupPath))
                action = SteamSetupAction.EnableBridge;
        }

        ct.ThrowIfCancellationRequested();
        var current = CheckSteam(storageRoot);
        if (current.State != SteamPreflightState.Ready)
            return current;
        if (!SteamInstallation.SamePath(exe, current.SteamExePath!))
            return current with { State = SteamPreflightState.NeedsSetup, SetupAction = SteamSetupAction.VerifyBridge,
                Message = "Steam 安装位置在检查期间发生变化。请再次检查。" };
        if (failure is null && (session is null || steam.CurrentSession() != session))
            failure = "Steam 会话在检查期间发生变化。请再次检查。";
        return failure is null
            ? current with { BridgeResponded = true, Message = "Steam 后台已响应。内容服务器将在实际下载时检查。" }
            : current with { State = SteamPreflightState.NeedsSetup, SetupAction = action, Message = failure };
    }, ct);

    public Task<IReadOnlyList<DownloadJob>> PrepareAsync(IEnumerable<BuildSpec> builds, string storageRoot, CancellationToken ct = default)
    {
        var list = builds.ToArray();
        return Task.Run<IReadOnlyList<DownloadJob>>(() =>
        {
            string root = NormalizeRoot(storageRoot);
            var jobs = new List<DownloadJob>();
            foreach (var build in list)
            {
                ct.ThrowIfCancellationRequested();
                ValidateBuild(build);
                var job = ControlQueue(() => repository.Enqueue(build, root));
                jobs.Add(job);
                JobChanged?.Invoke(job);
            }
            if (jobs.Count != 0) ScheduleQueue(root, jobs.Select(job => job.Id).ToHashSet(StringComparer.Ordinal));
            return jobs;
        }, ct);
    }

    public Task ResumeAsync(string? storageRoot, CancellationToken ct = default) => Task.Run(() =>
    {
        string? root = storageRoot is null ? null : NormalizeRoot(storageRoot);
        ControlQueue(() => repository.SetSetting("downloadQueuePaused", null));
        if (root is not null) ScheduleQueue(root);
    }, ct);

    public Task RetryAsync(string jobId, string storageRoot, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            string? root = ControlQueue(() =>
            {
                var item = repository.GetSavedJob(jobId);
                if (item is null || item.Checkpoint.CancellationRequested || item.Checkpoint.UninstallPending || item.Checkpoint.DeletionRequested
                    || item.Job.Stage is not (DownloadStage.Failed or DownloadStage.Paused or DownloadStage.WaitingForSteam))
                    return null;
                bool paused = IsQueuePaused();
                using var lease = AcquireRunner();
                if (!paused && lease is null) throw new IOException("当前有下载任务正在运行。");
                if (paused && (item.Checkpoint.Pending is not null || (lease is null && item.Job.Stage == DownloadStage.WaitingForSteam)))
                    return null;
                ValidateBuild(item.Job.Build);
                var retry = item.QueueForRetry();
                repository.SaveJob(retry.Job, retry.Checkpoint);
                if (!paused) retry = PrepareRetryFiles(retry, InstallDirectory(retry));
                JobChanged?.Invoke(retry.Job);
                return paused ? null : item.Root;
            });
            if (root is not null) ScheduleQueue(root);
        }, ct);

    private SavedJob PrepareRetryFiles(SavedJob item, string final)
    {
        bool exists = Directory.Exists(final);
        if (exists && (item.Checkpoint.RequiresRepair || !CanReadInstallMarker(final, item)))
        {
            if (!item.Checkpoint.RequiresRepair)
            {
                // Persist the reset before moving the installation so a restart can finish it.
                item = item with { Checkpoint = item.Checkpoint with { RequiresRepair = true } };
                repository.SaveJob(item.Job, item.Checkpoint);
            }
            string preserved = DepotManifest.SafePath(item.Root, Path.Combine(".downloads", item.Job.Id, "previous-client-" + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(Path.GetDirectoryName(preserved)!);
            Directory.Move(final, preserved);
            exists = false;
        }
        item = !exists && (item.Checkpoint.RequiresRepair || item.Job.Directory is not null)
            ? item with { Job = item.Job with { Directory = null }, Checkpoint = new JobCheckpoint() }
            : item with { Checkpoint = item.Checkpoint with { RetryRequested = false } };
        repository.SaveJob(item.Job, item.Checkpoint);
        return item;
    }

    private SavedJob PrepareJobRetry(string id, string final) => ControlQueue(() =>
    {
        ThrowIfCancellationRequested(id);
        return PrepareRetryFiles(FindJob(id), final);
    });

    public Task PauseQueueAsync() => Task.Run(() => ControlQueue(() => repository.SetSetting("downloadQueuePaused", "1")));

    public Task CancelAsync(string jobId, CancellationToken ct = default) => Task.Run(() =>
    {
        string? root = ControlQueue(() =>
        {
            var item = repository.GetSavedJob(jobId);
            if (item is null || item.Job.Stage is DownloadStage.Ready or DownloadStage.Failed or DownloadStage.Cancelled or DownloadStage.Uninstalled)
                return null;
            if (item.Checkpoint.Pending is null)
            {
                using var lease = AcquireRunner();
                if (lease is not null || item.Job.Stage is DownloadStage.Queued or DownloadStage.Paused)
                {
                    CompleteCancellation(item);
                    return null;
                }
            }
            var job = item.Job with { CancellationRequested = true, UpdatedAt = DateTimeOffset.UtcNow };
            repository.SaveJob(job, item.Checkpoint with { CancellationRequested = true });
            JobChanged?.Invoke(job);
            return item.Root;
        });
        if (root is not null) ScheduleQueue(root, cancellationOnly: true);
    }, ct);

    public Task ReconcileCancellationAsync(string jobId, CancellationToken ct = default) => Task.Run(() =>
    {
        var item = repository.GetSavedJob(jobId);
        if (item is { Checkpoint: { CancellationRequested: true, Pending: not null } })
            ScheduleQueue(item.Root, cancellationOnly: true);
    }, ct);

    public IReadOnlyList<string> DiscoverInstalledGamePaths()
    {
        try { return FindSteam()?.FindGames().Select(game => game.Directory).ToArray() ?? []; }
        catch (Exception error) when (IsOperational(error)) { return []; }
    }

    public Task<ClientVerificationResult> VerifyClientAsync(InstalledClient client, IProgress<double>? progress = null,
        CancellationToken ct = default, IReadOnlyList<BuildSpec>? indexedBuilds = null) => Task.Run<ClientVerificationResult>(async () =>
    {
        using var lease = AcquireRunner();
        if (lease is null) return new(false, "准备队列正在运行，完成后可重新校验客户端。");
        var item = repository.ReadQueue().FirstOrDefault(job => job.Job.Directory is string directory
            && SteamInstallation.SamePath(directory, client.Path));
        BuildSpec? build = item?.Job.Build ?? ReadBuildIdentity(client.Path);
        if (build is null)
        {
            var matches = indexedBuilds?.Where(candidate => candidate.GameVersion == client.Version
                && candidate.Profile == WTReplay.ClientCatalog.FullProfile
                && candidate.Profile == client.Profile).ToArray();
            if (matches is not { Length: 1 })
                return new(false, "版本索引中没有能唯一匹配该客户端的构建记录，暂时无法逐文件校验。");
            build = matches[0];
        }
        if (!HasValidBuildIdentity(build))
            return new(false, "该客户端的构建记录不完整，暂时无法逐文件校验。");

        (DepotManifest? Program, DepotManifest? Resource) manifests;
        try
        {
            var steam = FindSteam();
            if (steam is null) return new(false, "找不到本机的客户端文件清单，暂时无法逐文件校验。");
            manifests = ReadManifests(steam, build);
        }
        catch (Exception error) when (IsOperational(error))
        {
            return new(false, "本机的客户端文件清单无法读取，暂时无法逐文件校验。");
        }
        if (manifests.Program is null || manifests.Resource is null)
            return new(false, "本机缺少该版本的程序或资源文件清单，暂时无法逐文件校验。");

        try
        {
            await VerifyInstalledFiles(client.Path, manifests.Program, manifests.Resource, progress, ct);
            if (item is not null)
            {
                var verified = ReadMarker(client.Path, item)
                    ?? throw new InvalidDataException("已登记客户端的安装标记或核心文件发生变化。");
                if (item.Job.Stage != DownloadStage.Cancelled && (item.Job.Stage != DownloadStage.Ready || item.Checkpoint.RequiresRepair))
                    Publish(item, client.Path, verified);
            }
            return new(true, "程序和资源已通过逐文件校验。");
        }
        catch (Exception error) when (IsOperational(error))
        {
            if (item is not null)
                Save(item, DownloadStage.Failed, error.Message, item.Checkpoint with { RequiresRepair = true });
            return new(false, error.Message);
        }
    }, ct);

    private static async Task VerifyInstalledFiles(string directory, DepotManifest program, DepotManifest resource,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var files = MergeFiles(program, resource, directory);
        long total = files.Sum(entry => entry.File.Size);
        long examined = 0;
        var timer = Stopwatch.StartNew();
        foreach (var entry in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await entry.File.MatchesAsync(directory, cancellationToken))
                throw new InvalidDataException($"客户端文件缺失或未通过 SHA-1 校验：{entry.File.Path}");
            examined += entry.File.Size;
            if (timer.ElapsedMilliseconds >= 400)
            {
                progress?.Report(total == 0 ? 1 : (double)examined / total);
                timer.Restart();
            }
        }
        progress?.Report(1);
    }

    private static BuildSpec? ReadBuildIdentity(string path)
    {
        try
        {
            string marker = DepotManifest.SafePath(path, ".wtreplay-install.json");
            if (!File.Exists(marker)) return null;
            var identity = JsonSerializer.Deserialize<InstallMarker>(File.ReadAllText(marker))?.Identity;
            return identity is null ? null : new BuildSpec
            {
                Id = identity.BuildId, GameVersion = identity.GameVersion, Profile = identity.Profile,
                ProgramManifest = identity.ProgramManifest, ResourceManifest = identity.ResourceManifest
            };
        }
        catch (Exception error) when (IsOperational(error)) { return null; }
    }

    public Task StopForExitAsync()
    {
        ControlQueue(exiting.Cancel);
        lock (runnerGate)
            return runner;
    }

    public Task ReconcileLocalAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        string? root = ReconcileLocal(ct);
        if (root is not null) ScheduleQueue(root, cancellationOnly: true);
    }, ct);

    private string? ReconcileLocal(CancellationToken ct)
    {
        using var lease = AcquireRunner();
        if (lease is null) return null;
        MigrateTaskControls();
        string? cancellationRoot = null;
        foreach (var item in repository.ReadQueue())
        {
            ct.ThrowIfCancellationRequested();
            if (item.Checkpoint.DeletionRequested)
            {
                cancellationRoot ??= item.Root;
                continue;
            }
            if (item.Checkpoint.UninstallPending)
            {
                ReconcileUninstall(item);
                continue;
            }
            if (item.IsLegacyAutomaticReinstall)
            {
                ControlQueue(() => ReconcileLegacyAutomaticReinstall(item.Job.Id));
                continue;
            }
            if (item.Checkpoint.CancellationRequested)
            {
                if (item.Checkpoint.Pending is null) ControlQueue(() => CompleteCancellation(item));
                else
                {
                    cancellationRoot ??= item.Root;
                    Save(item, DownloadStage.WaitingForSteam, "等待核对 Steam 传输的结束状态。", item.Checkpoint);
                }
                continue;
            }
            if (item.Job.Stage is not (DownloadStage.Installing or DownloadStage.Verifying or DownloadStage.Preflight
                or DownloadStage.Downloading or DownloadStage.Ready)) continue;
            try
            {
                if (item.Checkpoint.Pending is not null)
                {
                    Save(item, DownloadStage.WaitingForSteam, "上次 Steam 传输待核对，点击继续可恢复。", item.Checkpoint);
                    continue;
                }
                ValidateBuild(item.Job.Build);
                string final = InstallDirectory(item);
                if (item.Job.Stage == DownloadStage.Ready) ReconcileReadyMarker(item, final);
                else if ((item.Job.Stage is DownloadStage.Installing or DownloadStage.Verifying) && Directory.Exists(final))
                {
                    if (item.Checkpoint.RequiresRepair || ReadMarker(final, item) is not InstalledClient client)
                        throw new InvalidDataException("无法确认已安装的客户端，重试时将保留原目录。");
                    Publish(item, final, client);
                }
                else
                    Save(item, DownloadStage.Paused, "上次准备中断，点击继续可从断点恢复。", item.Checkpoint with { PauseRequested = true });
            }
            catch (Exception error) when (IsOperational(error))
            {
                Save(item, DownloadStage.Failed, error.Message, item.Checkpoint);
            }
        }
        return cancellationRoot;
    }

    public Task<string> VerifyMetadataProbeAsync(string probeRoot, CancellationToken cancellationToken = default) =>
        Task.Run(() => ProbeMetadata(NormalizeRoot(probeRoot), recoverOnly: false, cancellationToken), cancellationToken);

    public Task<string> RecoverMetadataProbeAsync(string probeRoot, CancellationToken cancellationToken = default) =>
        Task.Run(() => ProbeMetadata(NormalizeRoot(probeRoot), recoverOnly: true, cancellationToken), cancellationToken);

    private async Task<string> ProbeMetadata(string root, bool recoverOnly, CancellationToken cancellationToken)
    {
        const string manifestId = "1979718592971703034";
        const string filter = "wt_firewall.vdf";
        var steam = FindSteam() ?? throw new IOException("找不到 Steam。");
        using var runnerLease = AcquireRunner() ?? throw new IOException("另一窗口正在处理下载。");
        using var steamLease = SteamTransferLease.TryAcquire(steam.Root) ?? throw new IOException("另一窗口正在使用此 Steam 下载目录。");
        string statePath = DepotManifest.SafePath(root, ".steam-probe-recovery.json");
        string target = SteamStage(root);
        if (File.Exists(statePath))
        {
            var saved = JsonSerializer.Deserialize<MetadataProbeState>(File.ReadAllText(statePath))
                ?? throw new IOException("Steam 探针恢复记录无效。");
            ValidateProbeState(steam, saved);
            return await CompleteProbe(steam, target, statePath, saved, manifestId, filter);
        }
        if (recoverOnly) return "没有待恢复的 Steam 下载探针。";
        if (!steam.HasSignedInUser())
            throw new IOException("Steam 登录会话未确认。请保持平时使用的 Steam 桌面客户端运行并登录后重试。");
        if (steam.GetDownloadFailure() is { } failure) throw failure;
        if (HasOpenConsoleTransfer(steam))
            throw new IOException("Steam 正在处理其他历史下载。请等待该下载完成后重试。");
        if (repository.ReadQueue().Any(item => item.Checkpoint.Pending is not null))
            throw new IOException("正在等待先前下载对账，请先恢复该任务。");
        _ = ReadProbeFile(steam, manifestId, filter);
        if ((await ReadFilter(steam, cancellationToken)).Length != 0)
            throw new IOException("Steam 已设置文件筛选器。请在其恢复为空后重试。");
        Directory.CreateDirectory(target);
        EnsureOwnedDirectory(root, target);
        if (Directory.EnumerateFileSystemEntries(target).Any()) throw new IOException("探针暂存目录须为空。");
        string? original = steam.ReadOutputTarget();
        var originalDirectory = new DirectoryInfo(steam.Output);
        if (originalDirectory.Exists && originalDirectory.LinkTarget is null)
            throw new IOException("当前 Steam 暂存是实际目录，探针只临时替换现有联接。");
        string? backup = original is null ? null : steam.Output + ".wtreplay-probe-" + Guid.NewGuid().ToString("N");
        EnsureLinkArguments(steam.Output, target);
        Directory.CreateDirectory(Path.GetDirectoryName(steam.Output)!);
        var session = steam.CurrentSession() ?? throw new IOException("探针启动前 Steam 会话已断开。");
        var state = new MetadataProbeState(steam.Output, original, backup, session, null, null, false);
        SaveProbeState(statePath, state);
        try
        {
            if (backup is not null) Directory.Move(steam.Output, backup);
            CreateStagingLink(steam, target);
            state = state with { RestoreFilter = true };
            SaveProbeState(statePath, state);
            await SetFilter(steam, filter, CancellationToken.None);
            state = state with { Position = SteamConsole.Capture(steam.ConsoleLog), SentAt = DateTimeOffset.Now };
            SaveProbeState(statePath, state);
            steam.Send("+download_depot", "236390", ProgramDepot.ToString(CultureInfo.InvariantCulture), manifestId);
        }
        catch (Exception error) when (IsOperational(error))
        {
            if (state.Position is null) await RestoreProbe(steam, target, statePath, state, filter);
            throw;
        }
        return await CompleteProbe(steam, target, statePath, state, manifestId, filter);
    }

    private async Task<string> CompleteProbe(SteamInstallation steam, string target, string statePath, MetadataProbeState state,
        string manifestId, string filter)
    {
        if (state.Position is null || state.SentAt is null)
        {
            await RestoreProbe(steam, target, statePath, state, filter);
            return "已恢复未提交下载的探针设置。";
        }
        var timer = Stopwatch.StartNew();
        string stage = DepotManifest.SafePath(target, $"depot_{ProgramDepot}");
        while (timer.Elapsed < TimeSpan.FromSeconds(45))
        {
            var result = SteamConsole.Observe(SteamConsole.ReadSince(steam.ConsoleLog, state.Position, state.SentAt.Value),
                ProgramDepot, manifestId, exclusiveRequest: true);
            if (result.Error is not null && !HasOpenConsoleTransfer(steam))
            {
                await RestoreProbe(steam, target, statePath, state, filter);
                throw steam.GetDownloadFailure() ?? new IOException(result.Error);
            }
            if (result.Output is string output && !HasOpenConsoleTransfer(steam))
            {
                await RestoreProbe(steam, target, statePath, state, filter);
                var expected = ReadProbeFile(steam, manifestId, filter);
                if ((!SteamInstallation.SamePath(output, Path.Combine(steam.Output, $"depot_{ProgramDepot}")) && !SteamInstallation.SamePath(output, stage))
                    || !await expected.MatchesAsync(stage, CancellationToken.None)
                    || Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).Count() != 1)
                    throw new IOException("探针文件数量、路径、大小或 SHA-1 校验失败。");
                return $"Steam 命令与完整小文件已核验：{expected.Path}（{expected.Size} 字节）";
            }
            if (!steam.IsRunningSession(state.Session) && !HasOpenConsoleTransfer(steam))
            {
                await RestoreProbe(steam, target, statePath, state, filter);
                return "已确认原 Steam 进程结束并恢复探针设置，未取得探针完成记录。";
            }
            await Task.Delay(500);
        }
        throw new IOException($"Steam 暂未确认探针下载结束。已在 {statePath} 保存恢复记录和临时联接，可继续核对。" );
    }

    private async Task RestoreProbe(SteamInstallation steam, string target, string statePath, MetadataProbeState state, string filter)
    {
        if (state.RestoreFilter && steam.HasRunningDesktop())
            await RestoreFilter(steam, filter, CancellationToken.None);
        var current = steam.ReadOutputTarget();
        bool alreadyRestored = current is not null && state.Original is not null && SteamInstallation.SamePath(current, state.Original);
        if (!alreadyRestored && current is not null)
        {
            if (!SteamInstallation.SamePath(current, target) || new DirectoryInfo(steam.Output).LinkTarget is null)
                throw new IOException("Steam 输出在探针期间被改变，已保留恢复记录。" );
            Directory.Delete(steam.Output);
        }
        if (!alreadyRestored && state.Backup is not null)
        {
            Directory.Move(state.Backup, steam.Output);
            if (steam.ReadOutputTarget() is not string restored || !SteamInstallation.SamePath(restored, state.Original!))
                throw new IOException("未能核对恢复后的 Steam 暂存联接。" );
        }
        File.Delete(statePath);
    }

    private DepotFile ReadProbeFile(SteamInstallation steam, string manifestId, string filter) =>
        ReadCachedManifest(steam, ProgramDepot, manifestId)?.Files.Single(file => file.Path.Equals(filter, StringComparison.OrdinalIgnoreCase))
        ?? throw new IOException("缺少探针使用的 .126 程序仓清单。" );

    private static void SaveProbeState(string path, MetadataProbeState state)
    {
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(state));
        File.Move(temporary, path, true);
    }

    private static void ValidateProbeState(SteamInstallation steam, MetadataProbeState state)
    {
        if (!SteamInstallation.SamePath(state.Output, steam.Output) || (state.Original is null) != (state.Backup is null)
            || (state.Backup is not null && !IsStagingBackupName(steam.Output, state.Backup, ".wtreplay-probe-")))
            throw new IOException("Steam 探针恢复记录与当前安装不匹配。" );
    }

    private static void CreateStagingLink(SteamInstallation steam, string target)
    {
        string command = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var start = new ProcessStartInfo(command, $"/d /v:off /c mklink /J \"{steam.Output}\" \"{target}\"")
        {
            UseShellExecute = false, CreateNoWindow = true
        };
        using var process = Process.Start(start) ?? throw new IOException("Windows 未能建立暂存目录联接。");
        process.WaitForExit();
        if (process.ExitCode != 0 || steam.ReadOutputTarget() is not string actual || !SteamInstallation.SamePath(actual, target))
            throw new IOException("无法建立 Steam 暂存目录联接，请核对目标卷和目录权限。");
    }

    private void ScheduleQueue(string root, IReadOnlySet<string>? verifyJobs = null, bool cancellationOnly = false)
    {
        lock (runnerGate)
        {
            if (exiting.IsCancellationRequested) return;
            runner = runner.ContinueWith(_ => RunQueue(root, verifyJobs, cancellationOnly), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        }
    }

    private async Task RunQueue(string root, IReadOnlySet<string>? verifyJobs, bool cancellationOnly)
    {
        using var lease = AcquireRunner();
        if (lease is null)
        {
            foreach (var item in repository.ReadQueue().Where(item => item.Checkpoint.DeletionRequested))
                ReportQueueWait(item, "另一窗口正在处理任务，请稍后重试删除。");
            return;
        }
        if ((cancellationOnly || IsQueuePaused()) && !repository.ReadQueue().Any(item => item.Checkpoint.CancellationRequested || item.Checkpoint.DeletionRequested))
            return;
        SteamTransferLease? steamLease = null;
        try
        {
            var steam = FindSteam();
            if (steam is not null)
            {
                steamLease = SteamTransferLease.TryAcquire(steam.Root);
                if (steamLease is null)
                {
                    foreach (var item in repository.ReadQueue().Where(NeedsWaitingStatus))
                        ReportQueueWait(item, "另一窗口正在使用此 Steam 下载目录。请等它完成后继续。");
                    return;
                }
            }
            await ProcessQueue(root, steam, verifyJobs, cancellationOnly);
        }
        catch (Exception error) when (IsOperational(error))
        {
            foreach (var item in repository.ReadQueue().Where(NeedsWaitingStatus))
                ReportQueueWait(item, error.Message);
        }
        finally { steamLease?.Dispose(); }

        bool NeedsWaitingStatus(SavedJob entry) => entry.Checkpoint.CancellationRequested || entry.Checkpoint.DeletionRequested
            || (!cancellationOnly && !IsQueuePaused() && SteamInstallation.SamePath(root, entry.Root)
                && entry.Job.Stage is DownloadStage.Queued or DownloadStage.Preflight);
    }

    private async Task ProcessQueue(string root, SteamInstallation? steam, IReadOnlySet<string>? verifyJobs, bool cancellationOnly)
    {
        try
        {
            if (!cancellationOnly && !IsQueuePaused()) await ValidatePublishedJobs(root, steam, exiting.Token, verifyJobs);
        }
        catch (OperationCanceledException) when (exiting.IsCancellationRequested) { return; }
        bool startSteam = true;
        var attemptedJobs = new HashSet<string>(StringComparer.Ordinal);
        while (!exiting.IsCancellationRequested)
        {
            var item = ControlQueue(() => ClaimNextJob(root, attemptedJobs, cancellationOnly));
            if (item is null)
                return;
            attemptedJobs.Add(item.Job.Id);
            try
            {
                if (item.Checkpoint.DeletionRequested) await ProcessDeletion(item, steam, exiting.Token);
                else await RunJob(item, steam, startSteam, exiting.Token);
            }
            catch (OperationCanceledException) when (exiting.IsCancellationRequested) { return; }
            catch (JobCancelledException)
            {
                ControlQueue(() => CompleteCancellation(FindJob(item.Job.Id)));
            }
            catch (QueuePausedException)
            {
                ControlQueue(() =>
                {
                    var latest = FindJob(item.Job.Id);
                    if (latest.Checkpoint.CancellationRequested && latest.Checkpoint.Pending is null)
                        CompleteCancellation(latest);
                    else if (IsJobPaused(item.Job.Id))
                        Save(latest, DownloadStage.Paused, "已暂停，点击继续处理剩余步骤。", latest.Checkpoint);
                });
                // A paused task does not prevent another queued task from running.
            }
            catch (Exception error) when (IsOperational(error))
            {
                if (ControlQueue(() =>
                {
                    var latest = FindJob(item.Job.Id);
                    if (latest.Checkpoint.Pending is not null)
                    {
                        Save(latest, DownloadStage.WaitingForSteam, error.Message, latest.Checkpoint);
                        return true;
                    }
                    if (latest.Checkpoint.CancellationRequested) CompleteCancellation(latest);
                    else if (latest.Job.Stage != DownloadStage.Queued || !latest.Checkpoint.RetryRequested)
                        Save(latest, DownloadStage.Failed, error.Message, latest.Checkpoint);
                    return false;
                })) return;
            }
            var current = repository.GetSavedJob(item.Job.Id);
            if (current is { Checkpoint.DeletionRequested: true } && !item.Checkpoint.DeletionRequested)
            {
                try { await ProcessDeletion(current, steam, exiting.Token); }
                catch (OperationCanceledException) when (exiting.IsCancellationRequested) { return; }
                current = repository.GetSavedJob(item.Job.Id);
            }
            if (current?.Checkpoint.Pending is not null && !current.Checkpoint.DeletionRequested)
                return;
            if (steam is not null && steam.HasRunningDesktop()) startSteam = false;
        }
    }

    private SavedJob? ClaimNextJob(string root, IReadOnlySet<string> attemptedJobs, bool cancellationOnly)
    {
        var entries = repository.ReadQueue();
        foreach (var item in entries.Where(item => item.Checkpoint.CancellationRequested && !item.Checkpoint.DeletionRequested && item.Checkpoint.Pending is null))
            CompleteCancellation(item);
        foreach (var item in entries.Where(item => item.IsLegacyAutomaticReinstall && !item.Checkpoint.DeletionRequested))
            ReconcileLegacyAutomaticReinstall(item.Job.Id);

        bool paused = cancellationOnly || IsQueuePaused();
        var deletion = entries.FirstOrDefault(item => item.Checkpoint.DeletionRequested && !attemptedJobs.Contains(item.Job.Id));
        if (deletion is not null) return deletion;
        var active = entries.FirstOrDefault(item => item.Checkpoint.Pending is not null);
        if (active is not null) return !attemptedJobs.Contains(active.Job.Id) && (!paused || active.Checkpoint.CancellationRequested) ? active : null;
        if (paused) return null;

        var next = entries.FirstOrDefault(item => !item.Checkpoint.CancellationRequested && !item.Checkpoint.DeletionRequested
            && !item.Checkpoint.PauseRequested && !item.IsLegacyAutomaticReinstall &&
            SteamInstallation.SamePath(root, item.Root) && !attemptedJobs.Contains(item.Job.Id) &&
            item.Job.Stage is not (DownloadStage.Ready or DownloadStage.Failed or DownloadStage.Cancelled or DownloadStage.Uninstalled));
        if (next is null) return null;
        Save(next, DownloadStage.Preflight, "正在检查 Steam 和磁盘空间", next.Checkpoint);
        return FindJob(next.Job.Id);
    }

    private async Task ValidatePublishedJobs(string root, SteamInstallation? steam, CancellationToken cancellationToken,
        IReadOnlySet<string>? verifyJobs)
    {
        foreach (var item in repository.ReadQueue(root).Where(entry => entry.Job.Stage == DownloadStage.Ready && !entry.Checkpoint.DeletionRequested))
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateBuild(item.Job.Build);
                string final = InstallDirectory(item);
                if (ReconcileReadyMarker(item, final) && steam is not null && verifyJobs?.Contains(item.Job.Id) == true)
                {
                    var manifests = ReadManifests(steam, item.Job.Build);
                    if (manifests.Program is not null && manifests.Resource is not null)
                        await VerifyInstalledFiles(final, manifests.Program, manifests.Resource, null, cancellationToken);
                }
            }
            catch (Exception error) when (IsOperational(error))
            {
                Save(item, DownloadStage.Failed, error.Message,
                    item.Checkpoint with { RequiresRepair = error is InvalidDataException || item.Checkpoint.RequiresRepair });
            }
        }
    }

    private bool ReconcileReadyMarker(SavedJob item, string final)
    {
        try
        {
            if ((File.GetAttributes(final) & FileAttributes.Directory) == 0)
                throw new IOException("客户端路径已被其他文件占用。");
        }
        catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException)
        {
            if (Directory.Exists(item.Root))
                ControlQueue(() => MarkUninstalled(FindJob(item.Job.Id), final, "安装目录已移除。可手动选择此版本重新安装。"));
            return false;
        }
        if (CanReadInstallMarker(final, item)) return true;
        Save(item, DownloadStage.Failed, "客户端文件发生变化。可保留原文件后重新准备客户端。", item.Checkpoint with { RequiresRepair = true });
        return false;
    }

    private async Task RunJob(SavedJob item, SteamInstallation? steam, bool startSteam, CancellationToken cancellationToken)
    {
        var build = item.Job.Build;
        ValidateBuild(build);
        ThrowIfCancellationRequested(item.Job.Id);
        if (item.Checkpoint.Pending is null && IsJobPaused(item.Job.Id)) throw new QueuePausedException();
        Directory.CreateDirectory(item.Root);
        string final = InstallDirectory(item);
        string work = DepotManifest.SafePath(item.Root, Path.Combine(".downloads", item.Job.Id));
        Directory.CreateDirectory(work);
        if (item.Checkpoint.RetryRequested && item.Checkpoint.Pending is null)
            item = PrepareJobRetry(item.Job.Id, final);
        if (item.Checkpoint.Pending is null && Directory.Exists(final))
        {
            if (item.Checkpoint.RequiresRepair)
                throw new IOException("客户端未通过清单校验。请重试任务以保留旧安装并补齐文件。");
            if (Directory.Exists(Path.Combine(work, "client")))
                throw new IOException("安装目录已被其他任务使用，请先核对资料库目录。");
            Publish(item, final, ReadMarker(final, item)
                ?? throw new IOException("安装目录已存在，无法确认是否属于此准备任务。"));
            return;
        }
        EnsureOwnedDirectory(item.Root, work);
        if (item.Checkpoint.Pending is { } pending)
        {
            if (steam is not null) VerifyPendingSteam(steam, pending);
            var check = CheckSteam(item.Root, null, requireSession: false, completedBytes: 0);
            if (steam is null || check.State != SteamPreflightState.Ready)
            {
                Save(item, DownloadStage.WaitingForSteam, check.Message, item.Checkpoint);
                return;
            }
            EnsureStage(steam, item.Root);
            await Follow(steam, item, work, cancellationToken);
            item = FindJob(item.Job.Id);
            ThrowIfCancellationRequested(item.Job.Id);
        }
        if (IsJobPaused(item.Job.Id)) throw new QueuePausedException();
        var manifests = ReadManifests(steam, build);
        if (manifests.Program is null || manifests.Resource is null)
        {
            if (!await EnsureDownloadSession()) return;
            await ObtainMetadata(steam!, item, work, manifests, cancellationToken);
            item = FindJob(item.Job.Id);
            manifests = ReadManifests(steam, build);
        }
        ThrowIfCancellationRequested(item.Job.Id);
        if (manifests.Program is null || manifests.Resource is null)
            throw new IOException("Steam 没有提供可读取的双仓清单，无法确定所需空间。");

        var files = MergeFiles(manifests.Program, manifests.Resource, work);
        var missingDepots = new List<(uint Depot, string Manifest, IReadOnlyList<DepotFile> Missing, bool EntireDepot)>();
        foreach (var (depot, manifestId, manifest) in new[]
        {
            (ProgramDepot, build.ProgramManifest, manifests.Program), (ResourceDepot, build.ResourceManifest, manifests.Resource)
        })
        {
            if (item.Checkpoint.CompletedDepots.Contains(depot)) continue;
            var missing = await PrepareLocalDepot(steam, item, work, depot, manifest, cancellationToken);
            if (missing.Count == 0) MarkDepotComplete(item, depot);
            else missingDepots.Add((depot, manifestId, missing, missing.Count == manifest.Files.Count));
            item = FindJob(item.Job.Id);
        }
        if (missingDepots.Count != 0)
        {
            EnsureFreeSpace(new DriveInfo(Path.GetPathRoot(item.Root)!), checked(missingDepots.Sum(depot => depot.Missing.Sum(file => file.Size)) + GiB));
            if (!await EnsureDownloadSession()) return;
            foreach (var (depot, manifest, missing, entireDepot) in missingDepots)
            {
                if (entireDepot)
                {
                    if (!await Begin(steam!, item, work, depot, manifest, false, cancellationToken))
                        throw new IOException("Steam 下载中断，继续时会先核对已有文件。");
                }
                else await DownloadMissingFiles(steam!, item, work, depot, manifest, missing, cancellationToken);
                item = FindJob(item.Job.Id);
            }
        }
        ThrowIfCancellationRequested(item.Job.Id);

        string install = DepotManifest.SafePath(work, "client");
        Directory.CreateDirectory(install);
        Save(item, DownloadStage.Verifying, "正在校验并组装客户端", item.Checkpoint, progress: 0);
        var stopwatch = Stopwatch.StartNew();
        long verifiedBytes = 0, total = files.Sum(file => file.File.Size);
        foreach (var entry in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { await MoveVerifiedFile(entry.File, entry.DepotRoot, install, cancellationToken); }
            catch (InvalidDataException)
            {
                var checkpoints = item.Checkpoint.CompletedDepots.Where(depot => !SteamInstallation.SamePath(entry.DepotRoot, WorkDepot(work, depot))).ToArray();
                Save(item, DownloadStage.Failed, "组装文件发生变化，重试时补齐缺失文件。", item.Checkpoint with { CompletedDepots = checkpoints });
                throw;
            }
            verifiedBytes += entry.File.Size;
            if (stopwatch.ElapsedMilliseconds >= 700)
            {
                ThrowIfCancellationRequested(item.Job.Id);
                if (IsJobPaused(item.Job.Id)) throw new QueuePausedException();
                stopwatch.Restart();
                Save(item, DownloadStage.Verifying, $"已校验 {FormatGiB(verifiedBytes)} / {FormatGiB(total)}", item.Checkpoint,
                    progress: total == 0 ? 1 : (double)verifiedBytes / total, activity: "校验并组装客户端");
            }
        }
        ThrowIfCancellationRequested(item.Job.Id);
        if (IsJobPaused(item.Job.Id)) throw new QueuePausedException();
        var identity = ReplayService.CreateInstallIdentity(install, build);
        Save(item, DownloadStage.Installing, "正在登记客户端", item.Checkpoint, progress: 1);
        string marker = DepotManifest.SafePath(install, ".wtreplay-install.json");
        string tempMarker = DepotManifest.SafePath(install, ".wtreplay-install.tmp");
        await File.WriteAllTextAsync(tempMarker, JsonSerializer.Serialize(new InstallMarker(item.Job.Id, build.Id, build.ProgramManifest, build.ResourceManifest, identity)),
            cancellationToken);
        ControlQueue(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfCancellationRequested(item.Job.Id);
            File.Move(tempMarker, marker, true);
            Directory.Move(install, final);
            Publish(item, final, InspectInstallation(item, final));
        });

        async Task<bool> EnsureDownloadSession()
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfCancellationRequested(item.Job.Id);
            if (IsJobPaused(item.Job.Id)) throw new QueuePausedException();
            var check = CheckSteam(item.Root, null, requireSession: false, completedBytes: 0);
            if (steam is null || check.State != SteamPreflightState.Ready)
            {
                Save(item, DownloadStage.WaitingForSteam, check.Message, item.Checkpoint);
                return false;
            }
            EnsureStage(steam, item.Root);
            if (!steam.HasSignedInUser() && startSteam)
            {
                Save(item, DownloadStage.WaitingForSteam, "正在等待 Steam 登录", item.Checkpoint);
                if (!steam.HasRunningDesktop()) steam.StartDesktop();
                var timer = Stopwatch.StartNew();
                while (!steam.HasSignedInUser() && timer.Elapsed < TimeSpan.FromSeconds(15) && !IsJobPaused(item.Job.Id))
                {
                    ThrowIfCancellationRequested(item.Job.Id);
                    await Task.Delay(500, cancellationToken);
                }
            }
            ThrowIfCancellationRequested(item.Job.Id);
            if (IsJobPaused(item.Job.Id)) throw new QueuePausedException();
            if (steam.HasSignedInUser()) return true;
            Save(item, DownloadStage.WaitingForSteam, SteamLoginRequiredMessage, item.Checkpoint);
            return false;
        }
    }

    private async Task ObtainMetadata(SteamInstallation steam, SavedJob item, string work,
        (DepotManifest? Program, DepotManifest? Resource) manifests, CancellationToken cancellationToken)
    {
        if (new DriveInfo(Path.GetPathRoot(item.Root)!).AvailableFreeSpace < GiB)
            throw new IOException("资料库磁盘至少需要 1 GiB 可用空间才能先获取清单。");
        if (manifests.Program is null)
        {
            await Begin(steam, item, work, ProgramDepot, item.Job.Build.ProgramManifest, true, cancellationToken);
            item = FindJob(item.Job.Id);
        }
        if (manifests.Resource is null)
            await Begin(steam, item, work, ResourceDepot, item.Job.Build.ResourceManifest, true, cancellationToken);
    }

    private async Task<IReadOnlyList<DepotFile>> PrepareLocalDepot(SteamInstallation? steam, SavedJob item,
        string work, uint depot, DepotManifest manifest, CancellationToken cancellationToken)
    {
        ThrowIfCancellationRequested(item.Job.Id);
        if (IsJobPaused(item.Job.Id)) throw new QueuePausedException();
        string target = WorkDepot(work, depot);
        Directory.CreateDirectory(target);
        string assembled = DepotManifest.SafePath(work, "client");
        var sources = FindReuseSources(steam, depot, target, work);
        Save(item, DownloadStage.Preflight, "正在核对本机文件和已下载暂存", item.Checkpoint);
        var progress = CreateFileProgress(item, DownloadStage.Preflight, depot);
        var cancelCheck = Stopwatch.StartNew();
        var maps = sources.Select(source => (Source: source, ByHash: source.Manifest?.Files.ToLookup(ContentKey))).ToArray();
        var copies = new List<(DepotFile SourceFile, DepotFile TargetFile, ReuseSource Source)>();
        var missing = new List<DepotFile>();
        var processed = 0;
        foreach (var file in manifest.Files)
        {
            CheckCancellation();
            progress("检查可复用文件", processed++, manifest.Files.Count);
            if (await file.MatchesAsync(assembled, cancellationToken) || await file.MatchesAsync(target, cancellationToken))
                continue;
            bool found = false;
            foreach (var (source, byHash) in maps)
            {
                var matches = byHash?[ContentKey(file)] ?? [];
                foreach (var candidate in matches.Prepend(file).DistinctBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase))
                {
                    if (!await SourceMatches(candidate, source.Root, cancellationToken)) continue;
                    copies.Add((candidate, file, source));
                    found = true;
                    break;
                }
                if (found) break;
            }
            if (!found) missing.Add(file);
        }
        progress("检查可复用文件", manifest.Files.Count, manifest.Files.Count);

        long copyBytes = copies.Where(copy => !copy.Source.Move).Sum(copy => copy.TargetFile.Size);
        if (copyBytes > 0)
            EnsureFreeSpace(new DriveInfo(Path.GetPathRoot(item.Root)!), checked(copyBytes + GiB));
        string temporary = DepotManifest.SafePath(work, ".wtreplay-reuse.tmp");
        int copied = 0;
        progress("复用本机文件", 0, copies.Count);
        foreach (var (sourceFile, targetFile, source) in copies)
        {
            CheckCancellation();
            if (source.Move)
                await MoveVerifiedFile(targetFile, source.Root, target, cancellationToken);
            else if (!await CopyMatchingFile(sourceFile, targetFile, source.Root, target, temporary, cancellationToken))
                throw new IOException($"本机复用文件在准备期间发生变化。请重试：{targetFile.Path}");
            progress("复用本机文件", ++copied, copies.Count);
        }
        return missing;

        void CheckCancellation()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cancelCheck.ElapsedMilliseconds < 500) return;
            ThrowIfCancellationRequested(item.Job.Id);
            if (IsJobPaused(item.Job.Id)) throw new QueuePausedException();
            cancelCheck.Restart();
        }
    }

    private IReadOnlyList<ReuseSource> FindReuseSources(SteamInstallation? steam, uint depot, string destination, string work)
    {
        var sources = new Dictionary<string, ReuseSource>(StringComparer.OrdinalIgnoreCase);
        foreach (string recovered in Directory.EnumerateDirectories(work).Where(path => IsTransferDirectory(path, depot)))
            Add(recovered, null, move: true);
        Add(WorkDepot(work, depot == ProgramDepot ? ResourceDepot : ProgramDepot), null);
        try
        {
            foreach (var game in steam?.FindGames() ?? [])
                Add(game.Directory, game.Manifests.GetValueOrDefault(depot));
        }
        catch (Exception error) when (IsOperational(error)) { }

        foreach (var client in repository.GetClients().Where(client => client.HasCoreResources))
        {
            string? manifest = null;
            try
            {
                string marker = DepotManifest.SafePath(client.Path, ".wtreplay-install.json");
                if (File.Exists(marker))
                {
                    var saved = JsonSerializer.Deserialize<InstallMarker>(File.ReadAllText(marker));
                    manifest = saved?.Identity is not null ? (depot == ProgramDepot ? saved.Program : saved.Resource) : null;
                }
                Add(client.Path, manifest);
            }
            catch (Exception error) when (IsOperational(error)) { }
        }
        foreach (string previous in Directory.EnumerateDirectories(work, "previous-client-*"))
            Add(previous, null);
        return [..sources.Values];

        void Add(string path, string? manifest, bool move = false)
        {
            path = Path.GetFullPath(path);
            if (!Directory.Exists(path) || SteamInstallation.SamePath(path, destination) || sources.ContainsKey(path)) return;
            DepotManifest? sourceManifest = null;
            if (manifest is not null && ValidId(manifest))
            {
                try { sourceManifest = ReadCachedManifest(steam, depot, manifest); }
                catch (Exception error) when (IsOperational(error)) { }
            }
            sources.Add(path, new ReuseSource(path, sourceManifest, move));
        }
    }

    private Action<string, int, int> CreateFileProgress(SavedJob item, DownloadStage stage, uint depot)
    {
        var timer = Stopwatch.StartNew();
        string previousActivity = "";
        return (activity, completed, total) =>
        {
            if (activity == previousActivity && completed != total && timer.ElapsedMilliseconds < 700) return;
            previousActivity = activity;
            timer.Restart();
            string depotName = depot == ProgramDepot ? "程序文件" : "游戏资源";
            Save(item, stage, $"{depotName} · 已处理 {completed:N0} / {total:N0} 个文件", item.Checkpoint,
                total == 0 ? 1 : (double)completed / total, activity: activity);
        };
    }

    private static async Task<bool> SourceMatches(DepotFile file, string source, CancellationToken cancellationToken)
    {
        try { return await file.MatchesAsync(source, cancellationToken); }
        catch (Exception error) when (IsOperational(error)) { return false; }
    }

    private static async Task<bool> CopyMatchingFile(DepotFile sourceFile, DepotFile targetFile, string source, string target,
        string temporary, CancellationToken cancellationToken)
    {
        string from = DepotManifest.SafePath(source, sourceFile.Path);
        string to = DepotManifest.SafePath(target, targetFile.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        try
        {
            File.Copy(from, temporary, true);
            var temporaryFile = targetFile with { Path = Path.GetFileName(temporary) };
            if (!await temporaryFile.MatchesAsync(Path.GetDirectoryName(temporary)!, cancellationToken)) return false;
            File.Move(temporary, to, true);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        finally { File.Delete(temporary); }
    }

    private void MarkDepotComplete(SavedJob item, uint depot)
    {
        var completed = item.Checkpoint.CompletedDepots.Append(depot).Distinct().ToArray();
        Save(item, DownloadStage.Preflight, "当前 Depot 的文件已就绪",
            item.Checkpoint with { Pending = null, CompletedDepots = completed });
    }

    private async Task<bool> Begin(SteamInstallation steam, SavedJob item, string work, uint depot, string manifest,
        bool metadataOnly, CancellationToken cancellationToken, string? fileFilter = null,
        int? batchNumber = null, int? batchCount = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfCancellationRequested(item.Job.Id);
        if (IsJobPaused(item.Job.Id))
            throw new QueuePausedException();
        EnsureStage(steam, item.Root);
        if (!steam.HasSignedInUser())
            throw new IOException("Steam 会话已断开。请重新登录后重试。");
        if (HasOpenConsoleTransfer(steam))
            throw new IOException("Steam 正在处理其他历史下载。请等它结束后重试。");
        if (steam.GetDownloadFailure() is { } failure) throw failure;
        string target = DepotManifest.SafePath(SteamStage(item.Root), $"depot_{depot}");
        if (Directory.Exists(target))
            throw new IOException($"Steam 暂存目录已含其他文件。请先核对并备份：{target}");
        string? filter = metadataOnly ? depot == ProgramDepot ? "wt_firewall.vdf" : "warthunder.yup" : fileFilter;
        var priorFilter = await ReadFilter(steam, cancellationToken);
        if (priorFilter.Length != 0)
            throw new IOException("Steam 控制台的文件筛选器已有设置。请待现有历史下载结束、恢复筛选器为空后重试。");

        var pending = new PendingDepot(depot, manifest, metadataOnly, SteamConsole.Capture(steam.ConsoleLog), DateTimeOffset.Now, false, filter,
            steam.CurrentSession(), null, Guid.NewGuid().ToString("N"), steam.Exe, batchNumber, batchCount);
        var checkpoint = item.Checkpoint with { Pending = pending };
        Save(item, DownloadStage.WaitingForSteam, $"等待 Steam 确认 Depot {depot}", checkpoint);
        var transferToken = metadataOnly ? CancellationToken.None : cancellationToken;
        if (filter is not null)
        {
            try { await SetFilter(steam, filter, transferToken); }
            catch (Exception error) when (IsOperational(error))
            {
                if (steam.HasSignedInUser())
                {
                    await RestoreFilter(steam, filter, transferToken);
                    Save(item, DownloadStage.Failed, error.Message, item.Checkpoint);
                }
                throw;
            }
        }
        try
        {
            SubmitDepot(item.Job.Id, cancellationToken, () =>
            {
                var sent = pending with { Sent = true, Log = SteamConsole.Capture(steam.ConsoleLog), SentAt = DateTimeOffset.Now };
                var submitted = checkpoint with { Pending = sent };
                Save(item, DownloadStage.WaitingForSteam, $"已提交 Depot {depot}，等待 Steam 应答", submitted);
                try { steam.Send("+download_depot", "236390", depot.ToString(CultureInfo.InvariantCulture), manifest); }
                catch (Exception error) when (IsOperational(error))
                {
                    // Steam might start the transfer before the acknowledgement reaches us.
                    Save(item, DownloadStage.WaitingForSteam, "未收到 Steam 命令回执，将先核对这次传输。", submitted);
                    throw;
                }
            });
        }
        catch (Exception error) when (error is QueuePausedException or JobCancelledException or OperationCanceledException)
        {
            if (filter is not null) await RestoreFilter(steam, filter, CancellationToken.None);
            Save(item, DownloadStage.Preflight, "尚未提交 Steam 下载", checkpoint with { Pending = null });
            throw;
        }
        return await Follow(steam, FindJob(item.Job.Id), work, transferToken);
    }

    private async Task<bool> Follow(SteamInstallation steam, SavedJob item, string work, CancellationToken cancellationToken)
    {
        var pending = item.Checkpoint.Pending!;
        var build = item.Job.Build;
        string manifestId = pending.Depot switch { ProgramDepot => build.ProgramManifest, ResourceDepot => build.ResourceManifest, _ => "" };
        if (!ValidId(manifestId) || pending.Manifest != manifestId)
            throw new InvalidDataException("Steam 下载恢复记录与任务清单不一致，已保留暂存。");
        DepotFile[]? batch = !pending.MetadataOnly && pending.Filter is not null
            ? ReadFullBatch(steam, build, pending) : null;
        if (pending.MetadataOnly) cancellationToken = CancellationToken.None;
        string expected = DepotManifest.SafePath(SteamStage(item.Root), $"depot_{pending.Depot}");
        string destination = TransferDirectory(work, pending);
        if (!pending.Sent)
        {
            if (pending.Filter is not null)
            {
                if (!steam.HasSignedInUser()) throw new IOException("请在 Steam 登录后继续，以便恢复历史下载设置。");
                await RestoreFilter(steam, pending.Filter, cancellationToken);
            }
            Save(item, DownloadStage.Preflight, "已恢复 Steam 筛选设置", item.Checkpoint with { Pending = null });
            return false;
        }
        var stopwatch = Stopwatch.StartNew();
        var activity = Stopwatch.StartNew();
        var lastFileCheck = TimeSpan.Zero;
        long observedOutputBytes = -1;
        DateTime lastOutputWrite = DateTime.MinValue;
        bool downloading = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FindJob(item.Job.Id).Checkpoint.DeletionRequested)
                throw new JobCancelledException();
            if (!Directory.Exists(destination))
            {
                var result = SteamConsole.Observe(SteamConsole.ReadSince(steam.ConsoleLog, pending.Log, pending.SentAt),
                    pending.Depot, pending.Manifest, exclusiveRequest: true);
                if (result.Error is not null)
                {
                    if (HasOpenConsoleTransfer(steam)) throw new IOException("收到 Steam 下载错误，仍有活动历史下载。完成后继续核对。");
                    if (pending.Filter is not null)
                        await RestoreFilter(steam, pending.Filter, cancellationToken);
                    PreservePartialTransfer(item, expected, pending);
                    if (CompleteCancellationAfterTransfer(item.Job.Id)) return false;
                    var failure = steam.GetDownloadFailure() ?? new IOException(result.Error);
                    Save(item, DownloadStage.Failed, failure.Message, item.Checkpoint with { Pending = null });
                    throw failure;
                }
                if (result.Output is string path)
                {
                    if (!SteamInstallation.SamePath(path, Path.Combine(steam.Output, $"depot_{pending.Depot}"))
                        && !SteamInstallation.SamePath(path, expected))
                        throw new IOException("Steam 报告的输出目录与本任务不一致。请核对控制台。");
                    EnsureStage(steam, item.Root);
                    EnsureOwnedDirectory(item.Root, expected);
                    if (HasOpenConsoleTransfer(steam)) throw new IOException("收到完成记录，但 Steam 仍有活动历史下载。完成后继续核对。");
                    if (Directory.Exists(expected))
                        Directory.Move(expected, destination);
                    else if (!pending.MetadataOnly && pending.Baseline is null
                        && !FindJob(item.Job.Id).Checkpoint.CancellationRequested)
                        throw new IOException("Steam 报告完成，输出目录却不存在。请核对 Steam 日志。");
                    break;
                }
                if (!downloading && result.Began)
                {
                    string depotName = pending.Depot == ProgramDepot ? "程序文件" : "游戏资源";
                    string message = pending.MetadataOnly ? "正在取得该版本的文件清单" : batch is not null
                        ? $"{depotName} · 本批 {batch.Length} 个文件，共 {FormatGiB(batch.Sum(file => file.Size))}"
                        : $"{depotName} · Steam 正在传输，完成后自动校验文件";
                    bool numberedBatch = pending.BatchNumber is > 0 && pending.BatchCount >= pending.BatchNumber;
                    string activityName = pending.MetadataOnly ? "读取构建清单" : numberedBatch
                        ? $"下载批次 {pending.BatchNumber} / {pending.BatchCount}" : "下载文件";
                    Save(item, DownloadStage.Downloading, message, item.Checkpoint,
                        numberedBatch ? (double)(pending.BatchNumber!.Value - 1) / pending.BatchCount!.Value : null,
                        activity: activityName);
                    downloading = true;
                    activity.Restart();
                }
            }
            else
                break;
            var session = steam.CurrentSession();
            if (session is null)
                throw new IOException("Steam 已退出或登出。重新登录后继续，应用会先核对该下载。");
            if (pending.Session is not null && !steam.IsRunningSession(pending.Session))
            {
                if (HasOpenConsoleTransfer(steam)) throw new IOException("Steam 已重启并正在处理历史下载。完成后继续核对当前任务。");
                if (pending.Filter is not null) await RestoreFilter(steam, pending.Filter, cancellationToken);
                PreservePartialTransfer(item, expected, pending);
                Save(item, DownloadStage.Preflight, "Steam 已重启，已保存可复用的暂存内容", item.Checkpoint with { Pending = null });
                return false;
            }
            if (!downloading && stopwatch.Elapsed > TimeSpan.FromSeconds(45))
                throw new IOException("Steam 未确认任务开始。请打开 Steam 核对，或重启 Steam 后继续以恢复任务。");
            if (pending.MetadataOnly && stopwatch.Elapsed > TimeSpan.FromSeconds(50))
                throw new IOException("Steam 尚未完成清单探测。已保存筛选设置，继续时会先核对 Steam 的完成记录。");
            if (downloading && stopwatch.Elapsed - lastFileCheck > TimeSpan.FromSeconds(30))
            {
                lastFileCheck = stopwatch.Elapsed;
                var (bytes, changed) = MeasureActivity(expected);
                if (bytes != observedOutputBytes || changed != lastOutputWrite)
                {
                    observedOutputBytes = bytes;
                    lastOutputWrite = changed;
                    activity.Restart();
                }
                if (activity.Elapsed > TimeSpan.FromMinutes(12))
                    throw new IOException("Steam 下载长时间未更新。请在 Steam 查看下载，确认后继续核对。");
            }
            await Task.Delay(1700, cancellationToken);
        }
        if (pending.Filter is not null)
            await RestoreFilter(steam, pending.Filter, cancellationToken);
        // Keep the settled download in the job's work directory for a future explicitly requested install.
        if (CompleteCancellationAfterTransfer(item.Job.Id)) return false;
        if (pending.MetadataOnly)
            Save(item, DownloadStage.Preflight, "Steam 已读取构建清单", item.Checkpoint with { Pending = null });
        else
        {
            try
            {
                var progress = CreateFileProgress(item, DownloadStage.Verifying, pending.Depot);
                if (batch is not null)
                    await ReconcileFileBatch(batch, destination, WorkDepot(work, pending.Depot), cancellationToken,
                        (done, total) => progress("校验本批下载文件", done, total));
                else
                {
                    var manifest = ReadCachedManifest(steam, pending.Depot, pending.Manifest)
                        ?? throw new IOException("Steam 已完成下载，但本机缺少可读取的清单。");
                    if (pending.Baseline is not null)
                    {
                        await ReconcileLegacyBaseline(manifest.Files, destination, WorkDepot(work, pending.Depot), cancellationToken,
                            (done, total) => progress("核对旧增量暂存", done, total));
                        Save(item, DownloadStage.Preflight, "已保留旧增量中通过校验的文件，将重新核对缺项。", item.Checkpoint with { Pending = null });
                        return true;
                    }
                    await ReconcileDepot(work, pending.Depot, manifest, destination, cancellationToken,
                        (done, total) => progress("校验下载文件", done, total));
                }
            }
            catch (InvalidDataException)
            {
                Save(item, DownloadStage.Failed, "下载文件缺失或未通过清单校验，请重试。", item.Checkpoint with { Pending = null });
                throw;
            }
            if (batch is not null)
                Save(item, DownloadStage.Preflight, "当前下载批次已通过校验", item.Checkpoint with { Pending = null });
            else MarkDepotComplete(item, pending.Depot);
        }
        return true;
    }

    private static void PreservePartialTransfer(SavedJob item, string expected, PendingDepot pending)
    {
        if (!Directory.Exists(expected)) return;
        EnsureOwnedDirectory(item.Root, expected);
        string work = DepotManifest.SafePath(item.Root, Path.Combine(".downloads", item.Job.Id));
        string destination = TransferDirectory(work, pending);
        if (Directory.Exists(destination))
            throw new IOException("此下载的本机暂存目录已存在，请核对 Steam 下载状态后继续。");
        Directory.Move(expected, destination);
    }

    private static string TransferDirectory(string work, PendingDepot pending) => DepotManifest.SafePath(work,
        $"{(pending.MetadataOnly ? "metadata" : "transfer")}-{pending.Depot}-{pending.TransferId ?? "recovered"}");

    private static bool IsTransferDirectory(string path, uint depot) =>
        Path.GetFileName(path).StartsWith($"transfer-{depot}-", StringComparison.OrdinalIgnoreCase)
        && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    private static (long Bytes, DateTime LastWrite) MeasureActivity(string path)
    {
        if (!Directory.Exists(path)) return (0, DateTime.MinValue);
        var directory = new DirectoryInfo(path);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Steam 下载目录出现意外联接。");
        long bytes = 0;
        DateTime latest = directory.LastWriteTimeUtc;
        foreach (var file in directory.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            if (!file.Exists) continue;
            bytes += file.Length;
            if (latest < file.LastWriteTimeUtc) latest = file.LastWriteTimeUtc;
        }
        return (bytes, latest);
    }

    private static async Task ReconcileDepot(string work, uint depot, DepotManifest manifest, string transfer,
        CancellationToken cancellationToken, Action<int, int>? progress = null)
    {
        string target = WorkDepot(work, depot);
        Directory.CreateDirectory(target);
        int completed = 0;
        progress?.Invoke(0, manifest.Files.Count);
        foreach (var file in manifest.Files)
        {
            await MoveVerifiedFile(file, transfer, target, cancellationToken);
            progress?.Invoke(++completed, manifest.Files.Count);
        }
    }

    private static async Task<string> ReadFilter(SteamInstallation steam, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var session = steam.CurrentSession() ?? throw new IOException("需要先在 Steam 桌面客户端登录。");
        var offset = SteamConsole.Capture(steam.ConsoleLog);
        var sent = DateTimeOffset.Now;
        await steam.SendAsync([SteamConsole.FilterCommand], cancellationToken);
        for (int attempt = 0; attempt < 30; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? result = SteamConsole.ObserveFilterQuery(SteamConsole.ReadSince(steam.ConsoleLog, offset, sent), steam.Exe,
                directCommand: true);
            if (steam.CurrentSession() != session) throw new IOException("Steam 会话已变化。请重新检查或继续下载。");
            if (result is not null) return result;
            await Task.Delay(100, cancellationToken);
        }
        throw new IOException("Steam 后台收到请求，控制台没有返回回执。请稍后重试。");
    }

    private static async Task SetFilter(SteamInstallation steam, string value, CancellationToken cancellationToken)
    {
        var session = steam.CurrentSession() ?? throw new IOException("需要先在 Steam 桌面客户端登录。");
        cancellationToken.ThrowIfCancellationRequested();
        steam.Send(SteamConsole.FilterCommand, value);
        // A query through the same Steam context confirms the value before submitting any download.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (steam.CurrentSession() != session) throw new IOException("Steam 会话已变化。请登录后继续。");
            if (await ReadFilter(steam, cancellationToken) == value) return;
            await Task.Delay(100, cancellationToken);
        }
        throw new IOException("Steam 文件筛选器未更新，已停止提交下载。请稍后重试。");
    }

    private static async Task RestoreFilter(SteamInstallation steam, string expected, CancellationToken cancellationToken)
    {
        string actual = await ReadFilter(steam, cancellationToken);
        if (IsExpectedFilter(expected, actual))
            await SetFilter(steam, "", cancellationToken);
        else if (actual.Length != 0)
            throw new IOException("Steam 文件筛选器已被其他操作更改。核对其内容后继续。");
    }

    internal static bool IsExpectedFilter(string expected, string actual) => actual == expected
        || (actual.Length != 0 && expected.Length > FileFilterLimit && expected.StartsWith(actual, StringComparison.Ordinal));

    private static IReadOnlyList<(DepotFile File, string DepotRoot)> MergeFiles(DepotManifest program, DepotManifest resource, string work)
    {
        var files = new Dictionary<string, (DepotFile File, string DepotRoot)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (manifest, depot) in new[] { (program, ProgramDepot), (resource, ResourceDepot) })
        {
            string root = WorkDepot(work, depot);
            foreach (var file in manifest.Files)
            {
                if (!files.TryAdd(file.Path, (file, root))
                    && (files[file.Path].File.Size != file.Size || !files[file.Path].File.Sha1.AsSpan().SequenceEqual(file.Sha1)))
                    throw new InvalidDataException($"两个 Depot 的内容冲突：{file.Path}");
            }
        }
        return files.Values.ToArray();
    }

    private static async Task MoveVerifiedFile(DepotFile file, string source, string target, CancellationToken cancellationToken)
    {
        if (await file.MatchesAsync(target, cancellationToken)) return;
        if (!await file.MatchesAsync(source, cancellationToken))
            throw new InvalidDataException($"Steam 下载文件缺失或校验失败：{file.Path}");
        string to = DepotManifest.SafePath(target, file.Path);
        string from = DepotManifest.SafePath(source, file.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to, true);
    }

    private static InstalledClient InspectInstallation(SavedJob item, string path)
    {
        var inspected = WTReplay.ClientCatalog.Inspect(path);
        if (!inspected.HasCoreResources || inspected.GameVersion != item.Job.Build.GameVersion)
            throw new InvalidDataException("组装后的客户端缺少核心文件，或其游戏版号与目标不符。");
        return new InstalledClient
        {
            Id = "steam-" + item.Job.Build.Id + "-" + item.Job.Build.Profile,
            Version = inspected.GameVersion, BuildId = item.Job.Build.Id, Profile = item.Job.Build.Profile,
            DisplayName = inspected.GameVersion + " · Steam",
            Path = path, ExecutablePath = inspected.ExecutablePath,
            HasCoreResources = true
        };
    }

    private static InstalledClient? ReadMarker(string directory, SavedJob item)
    {
        string marker = DepotManifest.SafePath(directory, ".wtreplay-install.json");
        if (!File.Exists(marker))
            return null;
        var saved = JsonSerializer.Deserialize<InstallMarker>(File.ReadAllText(marker));
        var build = item.Job.Build;
        return saved?.Identity is not null && saved.Job == item.Job.Id && saved.Build == build.Id
            && saved.Program == build.ProgramManifest && saved.Resource == build.ResourceManifest
            && ReplayService.CreateInstallIdentity(directory, build) == saved.Identity ? InspectInstallation(item, directory) : null;
    }

    private static bool CanReadInstallMarker(string directory, SavedJob item)
    {
        try { return ReadMarker(directory, item) is not null; }
        catch (Exception error) when (IsOperational(error)) { return false; }
    }

    private void Publish(SavedJob item, string final, InstalledClient client)
    {
        ControlQueue(() =>
        {
            ThrowIfCancellationRequested(item.Job.Id);
            Save(item, DownloadStage.Ready, "客户端已就绪", item.Checkpoint with { RequiresRepair = false, RetryRequested = false }, 1, final, client);
        });
    }

    private static bool HasOpenConsoleTransfer(SteamInstallation steam)
    {
        var window = SteamConsole.Capture(steam.ConsoleLog, fromStart: true);
        var since = steam.CurrentSession() is SteamSession session
            ? new DateTimeOffset(session.StartedUtcTicks, TimeSpan.Zero) : DateTimeOffset.Now.AddHours(-12);
        return SteamConsole.HasOpenTransfer(SteamConsole.ReadSince(steam.ConsoleLog, window, since));
    }

    private SteamInstallation? FindSteam() => SteamInstallation.Detect(repository.GetSetting("steamExePath"));

    private static void VerifyPendingSteam(SteamInstallation steam, PendingDepot pending)
    {
        if (pending.SteamExePath is null)
            throw new IOException("这项待恢复下载由旧版程序创建，没有保存原 Steam 路径。为避免接入错误的 Steam，下载记录已保留并停止自动恢复。");
        if (!SteamInstallation.SamePath(steam.Exe, pending.SteamExePath))
            throw new IOException($"这项待恢复下载绑定到原 Steam 安装 {pending.SteamExePath}。请切回该 Steam 客户端后继续核对。");
    }

    private FileStream? AcquireRunner()
    {
        try
        {
            return new FileStream(repository.DatabasePath + ".downloads.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) { return null; }
    }

    private SavedJob FindJob(string id) => repository.GetSavedJob(id) ?? throw new InvalidOperationException("下载任务已不存在。");

    private bool IsQueuePaused() => repository.GetSetting("downloadQueuePaused") == "1";

    // The last check and submission share a lock with pause and cancellation across app windows.
    private void SubmitDepot(string jobId, CancellationToken cancellationToken, Action submit) => ControlQueue(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var latest = FindJob(jobId);
        if (latest.Job.Stage == DownloadStage.Cancelled || latest.Checkpoint.CancellationRequested)
            throw new JobCancelledException();
        if (IsJobPaused(jobId)) throw new QueuePausedException();
        submit();
    });

    private T ControlQueue<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, queueControlMutex);
        try { mutex.WaitOne(); }
        catch (AbandonedMutexException) { }
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }

    private void ControlQueue(Action action) => ControlQueue(() => { action(); return true; });

    private void ThrowIfCancellationRequested(string jobId)
    {
        var latest = FindJob(jobId);
        if (latest.Job.Stage == DownloadStage.Cancelled || (latest.Checkpoint.CancellationRequested && latest.Checkpoint.Pending is null))
            throw new JobCancelledException();
    }

    private void CompleteCancellation(SavedJob item)
    {
        if (item.Checkpoint.DeletionRequested)
        {
            Save(item, DownloadStage.Deleting, "传输已结束，等待清理任务文件。", item.Checkpoint);
            return;
        }
        if (item.Job.Stage == DownloadStage.Cancelled) return;
        var job = item.Job with
        {
            Stage = DownloadStage.Cancelled, Message = "任务已取消，已下载文件保留。", Progress = null,
            CancellationRequested = false, HasPendingSteamTransfer = false, UpdatedAt = DateTimeOffset.UtcNow
        };
        repository.SaveJob(job, item.Checkpoint with { CancellationRequested = false, RetryRequested = false });
        JobChanged?.Invoke(job);
    }

    private bool CompleteCancellationAfterTransfer(string id) => ControlQueue(() =>
    {
        var item = FindJob(id);
        if (!item.Checkpoint.CancellationRequested) return false;
        CompleteCancellation(item with { Checkpoint = item.Checkpoint with { Pending = null } });
        return true;
    });

    private void Save(SavedJob item, DownloadStage stage, string message, JobCheckpoint checkpoint, double? progress = null,
        string? directory = null, InstalledClient? client = null, string? activity = null)
    {
        ControlQueue(() =>
        {
            var latest = FindJob(item.Job.Id);
            if (latest.Job.Stage == DownloadStage.Cancelled) return;
            checkpoint = checkpoint with
            {
                CancellationRequested = latest.Checkpoint.CancellationRequested, HistoryHidden = latest.Checkpoint.HistoryHidden,
                PauseRequested = stage != DownloadStage.Ready && (latest.Checkpoint.PauseRequested || stage == DownloadStage.Paused),
                DeletionRequested = latest.Checkpoint.DeletionRequested,
                DeletionApproval = latest.Checkpoint.DeletionApproval
            };
            if (checkpoint.DeletionRequested && stage is not (DownloadStage.Deleting or DownloadStage.DeleteFailed))
            {
                stage = DownloadStage.Deleting;
                message = checkpoint.Pending is not null ? "等待当前 Steam 传输结束后清理。" : "等待当前文件处理结束后清理。";
                activity = "等待清理";
                progress = null;
            }
            var job = item.Job with { Stage = stage, Message = message, Progress = progress, Activity = activity ?? "",
                Directory = directory ?? item.Job.Directory, UpdatedAt = DateTimeOffset.UtcNow,
                CancellationRequested = checkpoint.CancellationRequested, HasPendingSteamTransfer = checkpoint.Pending is not null,
                HistoryHidden = checkpoint.HistoryHidden, PauseRequested = checkpoint.PauseRequested,
                DeletionRequested = checkpoint.DeletionRequested, DeletionRemainingPaths = checkpoint.DeletionRemainingPaths };
            repository.SaveJob(job, checkpoint, client);
            JobChanged?.Invoke(job);
        });
    }

    private static void EnsureStage(SteamInstallation steam, string root)
    {
        string expected = SteamStage(root);
        string? current = steam.ReadOutputTarget();
        if (current is null || !SteamInstallation.SamePath(current, expected))
            throw new IOException("Steam 暂存目录与资料库不一致。请在设置中重新确认暂存位置。");
        EnsureOwnedDirectory(root, expected);
    }

    private static void EnsureOwnedDirectory(string root, string current)
    {
        _ = DepotManifest.SafePath(root, Path.GetRelativePath(root, current));
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("资料库根目录是联接。请选择实际存储目录。");
    }

    private static long? RequiredBytes((DepotManifest? Program, DepotManifest? Resource) manifests, BuildSpec build)
    {
        if (manifests.Program is not null && manifests.Resource is not null)
            return checked(manifests.Program.DiskBytes + manifests.Resource.DiskBytes + GiB);
        return build.EstimatedDiskGiB is double estimate && double.IsFinite(estimate) && estimate > 0 && estimate < 10000
            ? checked((long)Math.Ceiling(estimate * GiB) + 2 * GiB) : null;
    }

    private static long RemainingBytes(long required, long stagedBytes) => Math.Max(GiB, required - Math.Min(required, stagedBytes));

    private static void EnsureFreeSpace(DriveInfo volume, long required)
    {
        long available = volume.AvailableFreeSpace;
        if (available < required)
            throw new IOException($"当前可用 {FormatGiB(available)}，剩余步骤预计需要 {FormatGiB(required)}。请释放空间后重试。");
    }

    private static string ContentKey(DepotFile file) => $"{file.Size}:{Convert.ToHexString(file.Sha1)}";
    private static bool SameContent(DepotFile first, DepotFile second) => first.Size == second.Size && first.Sha1.AsSpan().SequenceEqual(second.Sha1);

    private DepotManifest? ReadCachedManifest(SteamInstallation? steam, uint depot, string manifest)
    {
        string cacheRoot = Path.Combine(Path.GetDirectoryName(repository.DatabasePath)!, "historical-metadata", "steam");
        return DepotManifest.TryRead(cacheRoot, depot, manifest, skipInvalidCache: true)
            ?? (steam is null ? null : DepotManifest.TryRead(steam.Root, depot, manifest, skipInvalidCache: true));
    }

    private (DepotManifest? Program, DepotManifest? Resource) ReadManifests(SteamInstallation? steam, BuildSpec build)
        => (ReadCachedManifest(steam, ProgramDepot, build.ProgramManifest),
            ReadCachedManifest(steam, ResourceDepot, build.ResourceManifest));

    private static void ValidateBuild(BuildSpec build)
    {
        if (!HasValidBuildIdentity(build))
            throw new InvalidDataException("该项没有可用的完整 Steam 客户端构建。");
    }

    private static bool HasValidBuildIdentity(BuildSpec build) =>
        ValidId(build.Id) && ValidId(build.ProgramManifest) && ValidId(build.ResourceManifest)
        && Version.TryParse(build.GameVersion, out var version) && version.Revision >= 0
        && build.Profile == WTReplay.ClientCatalog.FullProfile;

    private static bool ValidId(string id) => ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) && value > 0;
    private static string NormalizeRoot(string root)
    {
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (SteamInstallation.SamePath(normalized, Path.GetPathRoot(normalized)!))
            throw new IOException("请选择磁盘内的独立资料库目录。");
        return normalized;
    }
    private static string SteamStage(string root) => DepotManifest.SafePath(root, ".steam-staging");
    private static bool IsProbeStaging(string? path)
    {
        if (path is null || !Path.GetFileName(path).Equals(".steam-staging", StringComparison.OrdinalIgnoreCase)) return false;
        return File.Exists(Path.Combine(Path.GetDirectoryName(path)!, ".steam-probe-recovery.json"));
    }
    private static string InstallDirectory(SavedJob item) => DepotManifest.SafePath(item.Root, $"steam-{item.Job.Build.Id}-{item.Job.Build.Profile}");
    private static string WorkDepot(string work, uint depot) => DepotManifest.SafePath(work, $"depot-{depot}");
    private static string FormatGiB(long bytes) => $"{(double)bytes / GiB:0.00} GiB";
    private static SteamPreflight Result(SteamSetupAction action, string text, SteamPreflightState state = SteamPreflightState.NeedsSetup) =>
        new() { State = state, SetupAction = action, Message = text };
    private static bool IsOperational(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
        or InvalidOperationException or OverflowException or System.ComponentModel.Win32Exception or JsonException;
    private static void EnsureLinkArguments(params string[] paths)
    {
        if (paths.Any(path => path.IndexOfAny(['"', '%', '!', '&', '^', '|', '<', '>', '\r', '\n']) >= 0))
            throw new IOException("当前目录含 Steam 暂存联接不支持的字符。请选择另一个资料库目录。");
    }

    private sealed class QueuePausedException : Exception;
    private sealed class JobCancelledException : Exception;
    private sealed record InstallMarker(string Job, string Build, string Program, string Resource, BuildInstallIdentity? Identity);
    private sealed record ReuseSource(string Root, DepotManifest? Manifest, bool Move);
    private sealed record StagingChange(string Output, string Target, string? Original, string? Backup);
    private sealed record MetadataProbeState(string Output, string? Original, string? Backup, SteamSession Session,
        LogPosition? Position, DateTimeOffset? SentAt, bool RestoreFilter);
}

internal sealed record PendingDepot(uint Depot, string Manifest, bool MetadataOnly, LogPosition Log, DateTimeOffset SentAt, bool Sent, string? Filter,
    SteamSession? Session = null, string? Baseline = null, string? TransferId = null, string? SteamExePath = null,
    int? BatchNumber = null, int? BatchCount = null);

internal sealed record JobCheckpoint
{
    public PendingDepot? Pending { get; init; }
    public IReadOnlyList<uint> CompletedDepots { get; init; } = [];
    public bool RequiresRepair { get; init; }
    public bool RetryRequested { get; init; }
    public bool CancellationRequested { get; init; }
    public bool HistoryHidden { get; init; }
    public bool UninstallPending { get; init; }
    public bool PauseRequested { get; init; }
    public bool DeletionRequested { get; init; }
    public TaskDeletionApproval? DeletionApproval { get; init; }
    public IReadOnlyList<string> DeletionRemainingPaths { get; init; } = [];
}

internal sealed record SavedJob(string Root, DownloadJob Job, JobCheckpoint Checkpoint)
{
    public bool IsLegacyAutomaticReinstall => Job.Stage == DownloadStage.Queued && Job.Directory is null
        && Job.Message == "本机安装目录已不存在，可重新准备";

    public SavedJob QueueForRetry() => this with
    {
        Job = Job with { Stage = DownloadStage.Queued, Message = "等待重试", Progress = null, Activity = "", HistoryHidden = false, UpdatedAt = DateTimeOffset.UtcNow },
        Checkpoint = Checkpoint with { RetryRequested = true, HistoryHidden = false, PauseRequested = false }
    };
}

public sealed record ClientVerificationResult(bool Success, string Message);
public sealed record HistoricalBuildDiscoveryResult(IReadOnlyList<HistoricalBuildCandidate> Candidates,
    int ScannedCandidateCount, IReadOnlyList<string> ScannedFiles, IReadOnlyList<string> Warnings);
