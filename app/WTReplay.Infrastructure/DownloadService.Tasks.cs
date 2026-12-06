using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WTReplay.Core;

namespace WTReplay.Infrastructure;

public sealed record TaskDeletionPreview(string JobId, string StorageRoot, IReadOnlyList<string> Paths)
{
    public string Fingerprint { get; init; } = "";
}

public sealed class TaskDeletionChangedException : IOException
{
    public TaskDeletionChangedException() : base("任务的清理范围或文件归属已变化，请重新查看并确认。") { }
}

internal sealed record TaskDeletionApproval(BuildSpec Build, IReadOnlyList<string> Paths, PendingDepot? Pending);

public sealed partial class DownloadService
{
    public Task PauseAsync(string jobId) => Task.Run(() => ControlQueue(() =>
    {
        var item = repository.GetSavedJob(jobId);
        if (item is null || item.Checkpoint.DeletionRequested || item.Checkpoint.PauseRequested
            || item.Job.Stage is DownloadStage.Ready or DownloadStage.Cancelled or DownloadStage.Uninstalled or DownloadStage.Failed)
            return;
        using var lease = AcquireRunner();
        bool settled = item.Checkpoint.Pending is null && (lease is not null || item.Job.Stage == DownloadStage.Queued);
        var job = item.Job with
        {
            Stage = settled ? DownloadStage.Paused : item.Job.Stage,
            Message = settled ? "已暂停，点击继续可恢复。" : "正在暂停，等待当前文件或 Steam 传输结束。",
            PauseRequested = true, UpdatedAt = DateTimeOffset.UtcNow
        };
        repository.SaveJob(job, item.Checkpoint with { PauseRequested = true });
        JobChanged?.Invoke(job);
    }));

    public Task ContinueAsync(string jobId) => Task.Run(() =>
    {
        string? root = ControlQueue(() =>
        {
            var item = repository.GetSavedJob(jobId);
            if (item is null || item.Checkpoint.DeletionRequested || item.Checkpoint.UninstallPending
                || item.Job.Stage == DownloadStage.Ready) return null;
            if (!item.Checkpoint.PauseRequested && item.Job.Stage is DownloadStage.Preflight or DownloadStage.Downloading
                or DownloadStage.Verifying or DownloadStage.Installing) return null;
            // A pause can be withdrawn while the existing runner is finishing its transfer.
            var next = item.Checkpoint.Pending is not null || item.Job.Stage is DownloadStage.Preflight
                or DownloadStage.Downloading or DownloadStage.Verifying or DownloadStage.Installing
                ? item : item.QueueForRetry();
            var checkpoint = next.Checkpoint with { PauseRequested = false, CancellationRequested = false };
            var job = next.Job with
            {
                PauseRequested = false, CancellationRequested = false, Message = "已继续，正在核对已有文件。",
                UpdatedAt = DateTimeOffset.UtcNow
            };
            repository.SaveJob(job, checkpoint);
            JobChanged?.Invoke(job);
            return item.Root;
        });
        if (root is not null) ScheduleQueue(root);
    });

    public Task<TaskDeletionPreview> PreviewTaskDeletionAsync(string jobId) => Task.Run(() => ControlQueue(() =>
    {
        var item = FindJob(jobId);
        var scope = CreateDeletionApproval(item);
        return new TaskDeletionPreview(item.Job.Id, item.Root, scope.Paths)
        {
            Fingerprint = DeletionFingerprint(scope)
        };
    }));

    public Task DeleteAsync(string jobId, TaskDeletionPreview preview) => Task.Run(() =>
    {
        string? root = ControlQueue(() =>
        {
            var item = repository.GetSavedJob(jobId);
            if (item is null) return null;
            if (preview.JobId != jobId || !SteamInstallation.SamePath(preview.StorageRoot, item.Root))
                throw new TaskDeletionChangedException();
            if (item.Checkpoint.DeletionRequested && item.Job.Stage == DownloadStage.Deleting
                && item.Checkpoint.DeletionApproval is { } approved
                && preview.Fingerprint == DeletionFingerprint(approved)
                && SameDeletionPaths(preview.Paths, approved.Paths))
            {
                RequireDeletionApproval(item);
                return item.Root;
            }
            var scope = CreateDeletionApproval(item);
            if (preview.Fingerprint != DeletionFingerprint(scope) || !SameDeletionPaths(preview.Paths, scope.Paths))
                throw new TaskDeletionChangedException();
            var checkpoint = item.Checkpoint with
            {
                DeletionRequested = true, CancellationRequested = true, PauseRequested = false,
                RetryRequested = false, HistoryHidden = false, DeletionRemainingPaths = [], DeletionApproval = scope
            };
            var job = item.Job with
            {
                Stage = DownloadStage.Deleting, DeletionRequested = true, CancellationRequested = true,
                PauseRequested = false, HistoryHidden = false, DeletionRemainingPaths = [],
                Message = "正在删除，当前传输结束后清理任务文件。", Activity = "等待清理", Progress = null,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            repository.SaveJob(job, checkpoint);
            JobChanged?.Invoke(job);
            return item.Root;
        });
        if (root is not null) ScheduleQueue(root, cancellationOnly: true);
    });

    private static TaskDeletionApproval CreateDeletionApproval(SavedJob item)
    {
        string installation = DeletionInstallDirectory(item);
        if (item.Job.Directory is string actual && !SteamInstallation.SamePath(actual, installation))
            throw new IOException("任务登记的安装位置与预计清理位置不一致，请先核对。");
        var paths = new List<string> { WorkDirectory(item), installation };
        if (item.Checkpoint.Pending is { } pending) paths.Add(DeletionStagingDirectory(item, pending));
        return new(item.Job.Build, paths.ToArray(), item.Checkpoint.Pending);
    }

    private static string DeletionFingerprint(TaskDeletionApproval approval) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(approval))));

    private static bool SameDeletionPaths(IReadOnlyList<string> first, IReadOnlyList<string> second) =>
        first.Count == second.Count && first.Zip(second).All(pair => SteamInstallation.SamePath(pair.First, pair.Second));

    private static void RequireDeletionApproval(SavedJob item)
    {
        var approved = item.Checkpoint.DeletionApproval ?? throw new TaskDeletionChangedException();
        var current = CreateDeletionApproval(item);
        if (approved.Build != current.Build
            || current.Paths.Any(path => !approved.Paths.Any(original => SteamInstallation.SamePath(path, original)))
            || current.Pending is not null && current.Pending != approved.Pending)
            throw new TaskDeletionChangedException();
    }

    private async Task ProcessDeletion(SavedJob item, SteamInstallation? steam, CancellationToken cancellationToken)
    {
        var remaining = new List<string>();
        try
        {
            string work = WorkDirectory(item);
            string final = DeletionInstallDirectory(item);
            remaining.Add(work);
            remaining.Add(final);
            RequireDeletionApproval(item);
            EnsureDeletionOwnership(item, work, final);
            if (!Directory.Exists(Path.GetPathRoot(item.Root)))
                throw new IOException("任务所在磁盘当前不可用，无法确认文件是否已清理。");
            if (item.Checkpoint.Pending is { } pending)
            {
                remaining.Add(DeletionStagingDirectory(item, pending));
                await SettleDeletingTransfer(item, steam, cancellationToken);
                item = FindJob(item.Job.Id);
                remaining.RemoveAt(remaining.Count - 1);
            }
            RequireDeletionApproval(item);
            cancellationToken.ThrowIfCancellationRequested();
            Save(item, DownloadStage.Deleting, "正在清理任务文件、暂存和备份。", item.Checkpoint,
                activity: "清理任务文件");

            // Move an owned installation into the task directory before removing anything.
            // After a restart, that directory remains sufficient to finish partial cleanup.
            if (PathMayRemain(final))
            {
                EnsureDeletionInstallMarker(item, final);
                EnsureClientNotRunning(final);
                string detached = DetachedClientDirectory(item);
                if (PathMayRemain(detached)) throw new IOException($"安装目录与卸载备份同时存在，请核对 {detached}");
                Directory.CreateDirectory(work);
                ControlQueue(() =>
                {
                    var latest = FindJob(item.Job.Id);
                    RequireDeletionApproval(latest);
                    EnsureDeletionOwnership(latest, work, final);
                    repository.SaveJob(latest.Job, latest.Checkpoint with { UninstallPending = true });
                    Directory.Move(final, detached);
                });
            }

            var errors = new List<string>();
            RequireDeletionApproval(FindJob(item.Job.Id));
            EnsureClientNotRunning(work);
            DeleteTaskTree(item, work, errors, cancellationToken);
            if (errors.Count != 0) throw new IOException(string.Join(Environment.NewLine, errors.Take(12)));
            if (PathMayRemain(WorkDirectory(item)) || PathMayRemain(DeletionInstallDirectory(item)))
                throw new IOException("清理后仍发现任务文件，请点击删除重试。");
            ControlQueue(() =>
            {
                var latest = FindJob(item.Job.Id);
                RequireDeletionApproval(latest);
                if (!latest.Checkpoint.DeletionRequested || latest.Checkpoint.Pending is not null)
                    throw new IOException("任务传输状态发生变化，保留记录等待再次核对。");
                repository.DeleteJob(item.Job.Id, final);
            });
            JobChanged?.Invoke(item.Job with { Stage = DownloadStage.Deleted, Message = "已删除", Directory = final });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (IsOperational(error) || error is SqliteException)
        {
            ControlQueue(() =>
            {
                var latest = FindJob(item.Job.Id);
                // Keep inaccessible paths as unresolved instead of treating an access error as absence.
                var paths = remaining.Where(PathMayRemain).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var checkpoint = latest.Checkpoint with { DeletionRemainingPaths = paths };
                Save(latest, DownloadStage.DeleteFailed,
                    "删除未完成。" + error.Message + "\n点击“删除”重试清理。", checkpoint);
            });
        }
    }

    private async Task SettleDeletingTransfer(SavedJob item, SteamInstallation? steam, CancellationToken cancellationToken)
    {
        var pending = item.Checkpoint.Pending!;
        if (steam is null) throw new IOException("找不到该任务绑定的 Steam，传输与暂存仍待核对。");
        VerifyPendingSteam(steam, pending);
        string staging = DeletionStagingDirectory(item, pending);
        string work = WorkDirectory(item);
        var timer = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool running = steam.HasRunningDesktop();
            var result = SteamConsole.Observe(SteamConsole.ReadSince(steam.ConsoleLog, pending.Log, pending.SentAt),
                pending.Depot, pending.Manifest, exclusiveRequest: true);
            if (result.Output is string output && !SteamInstallation.SamePath(output, staging)
                && !SteamInstallation.SamePath(output, Path.Combine(steam.Output, $"depot_{pending.Depot}")))
                throw new IOException("Steam 报告的输出目录与本任务不一致，暂存已保留，请核对后重试。");
            bool originalEnded = pending.Session is not null && !steam.IsRunningSession(pending.Session);
            bool settled = !pending.Sent || !running || originalEnded || result.Error is not null || result.Output is not null;
            if (settled)
            {
                if (!running && pending.Filter is not null)
                    throw new IOException("请启动此任务绑定的 Steam 后重试删除，以核对并恢复下载筛选器。");
                if (running && HasOpenConsoleTransfer(steam))
                    throw new IOException("Steam 还有活动传输，暂存归属待核对，请在传输结束后重试删除。");
                if (!pending.Sent && PathMayRemain(staging))
                    throw new IOException($"此任务尚未提交 Steam 下载，无法确认暂存归属，已保留 {staging}");
                if (running && pending.Filter is not null) await RestoreFilter(steam, pending.Filter, cancellationToken);
                if (PathMayRemain(staging))
                {
                    EnsureStage(steam, item.Root);
                    Directory.CreateDirectory(work);
                    PreservePartialTransfer(item, staging, pending);
                }
                if (PathMayRemain(staging)) throw new IOException($"传输暂存仍有残留 {staging}");
                Save(item, DownloadStage.Deleting, "传输已结束，开始清理任务文件。",
                    item.Checkpoint with { Pending = null }, activity: "清理任务文件");
                return;
            }
            if (!result.Began && timer.Elapsed > TimeSpan.FromSeconds(45))
                throw new IOException("Steam 尚未确认这次传输是否结束，恢复记录已保留。请检查 Steam 后重试删除。");
            Save(item, DownloadStage.Deleting, "等待当前 Steam 传输结束，随后自动清理。可关闭软件，下次启动继续处理。",
                item.Checkpoint, activity: "等待 Steam 传输结束");
            await Task.Delay(1700, cancellationToken);
        }
    }

    private static string DeletionInstallDirectory(SavedJob item)
    {
        // Retired installations remain eligible for cleanup when upgrading an existing library.
        if (!ValidId(item.Job.Build.Id) || item.Job.Build.Profile is not ("full" or "minimal"))
            throw new IOException("任务安装目录标识无效，无法确认清理范围。");
        return MaintenancePath(item, $"steam-{item.Job.Build.Id}-{item.Job.Build.Profile}");
    }

    private static string DeletionStagingDirectory(SavedJob item, PendingDepot pending)
    {
        string expected = pending.Depot switch { ProgramDepot => item.Job.Build.ProgramManifest, ResourceDepot => item.Job.Build.ResourceManifest, _ => "" };
        if (expected.Length == 0 || pending.Manifest != expected
            || pending.TransferId is not null && !Guid.TryParseExact(pending.TransferId, "N", out _))
            throw new IOException("传输恢复记录与任务不一致，已停止清理暂存。");
        return MaintenancePath(item, Path.Combine(".steam-staging", $"depot_{pending.Depot}"));
    }

    private static void EnsureDeletionInstallMarker(SavedJob item, string directory)
    {
        var marker = JsonSerializer.Deserialize<InstallMarker>(File.ReadAllText(DepotManifest.SafePath(directory, ".wtreplay-install.json")));
        if (marker is null || marker.Job != item.Job.Id || marker.Build != item.Job.Build.Id
            || marker.Program != item.Job.Build.ProgramManifest || marker.Resource != item.Job.Build.ResourceManifest
            || marker.Identity is { } identity && (identity.Profile != item.Job.Build.Profile
                || identity.BuildId != item.Job.Build.Id || identity.GameVersion != item.Job.Build.GameVersion
                || identity.ProgramManifest != item.Job.Build.ProgramManifest || identity.ResourceManifest != item.Job.Build.ResourceManifest))
            throw new IOException($"安装标记与此任务不一致，需核对目录 {directory}");
    }

    private void EnsureDeletionOwnership(SavedJob item, string work, string final)
    {
        foreach (var other in repository.ReadQueue().Where(other => other.Job.Id != item.Job.Id))
        {
            if (item.Checkpoint.Pending is { } pending && other.Checkpoint.Pending is { } otherPending
                && SteamInstallation.SamePath(DeletionStagingDirectory(item, pending), DeletionStagingDirectory(other, otherPending)))
                throw new IOException("同一 Steam 暂存仍被其他任务引用，已停止清理，请先核对传输记录。");
            if (PathsOverlap(work, WorkDirectory(other)) || PathsOverlap(final, WorkDirectory(other))
                || PathsOverlap(work, DeletionInstallDirectory(other)) || PathsOverlap(final, DeletionInstallDirectory(other))
                || Path.GetFullPath(other.Root).StartsWith(work + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || Path.GetFullPath(other.Root).StartsWith(final + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("清理范围与其他任务重叠，需先核对资料库目录。");
        }
        foreach (var client in repository.GetClients())
        {
            if (SteamInstallation.SamePath(client.Path, final)) continue;
            if (PathsOverlap(work, client.Path) || PathsOverlap(final, client.Path))
                throw new IOException($"清理范围包含其他已登记客户端 {client.Path}");
        }
    }

    private static bool PathsOverlap(string first, string second)
    {
        first = Path.TrimEndingDirectorySeparator(Path.GetFullPath(first));
        second = Path.TrimEndingDirectorySeparator(Path.GetFullPath(second));
        return SteamInstallation.SamePath(first, second)
            || first.StartsWith(second + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || second.StartsWith(first + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathMayRemain(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception error) when (IsOperational(error)) { return true; }
    }

    private static void DeleteTaskTree(SavedJob item, string path, List<string> errors, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            path = MaintenancePath(item, Path.GetRelativePath(item.Root, path));
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("目录中存在联接或符号链接，需要先核对归属。");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                foreach (string child in Directory.EnumerateFileSystemEntries(path).ToArray())
                    DeleteTaskTree(item, child, errors, cancellationToken);
                if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                Directory.Delete(MaintenancePath(item, Path.GetRelativePath(item.Root, path)), recursive: false);
            }
            else
            {
                if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                File.Delete(path);
            }
        }
        catch (Exception error) when (IsOperational(error)) { errors.Add(path + "\n" + error.Message); }
    }

    private void MigrateTaskControls()
    {
        ControlQueue(() =>
        {
            bool paused = IsQueuePaused();
            foreach (var item in repository.ReadQueue())
            {
                bool pauseTask = !item.Checkpoint.DeletionRequested && (item.Job.Stage == DownloadStage.Paused
                    || paused && item.Job.Stage is DownloadStage.Queued or DownloadStage.Preflight or DownloadStage.Downloading
                        or DownloadStage.WaitingForSteam or DownloadStage.Verifying or DownloadStage.Installing);
                if (item.Checkpoint.HistoryHidden || pauseTask && !item.Checkpoint.PauseRequested)
                    repository.SaveJob(item.Job, item.Checkpoint with
                    { HistoryHidden = false, PauseRequested = item.Checkpoint.PauseRequested || pauseTask });
            }
            if (paused) repository.SetSetting("downloadQueuePaused", null);
        });
    }

    private bool IsJobPaused(string id) => IsQueuePaused() || FindJob(id).Checkpoint.PauseRequested;

    private void ReportQueueWait(SavedJob item, string message)
    {
        if (!item.Checkpoint.DeletionRequested)
        {
            Save(item, DownloadStage.WaitingForSteam, message, item.Checkpoint);
            return;
        }
        var paths = new List<string>();
        try
        {
            paths.Add(WorkDirectory(item));
            paths.Add(DeletionInstallDirectory(item));
            if (item.Checkpoint.Pending is { } pending) paths.Add(DeletionStagingDirectory(item, pending));
        }
        catch (Exception error) when (IsOperational(error)) { message += " " + error.Message; }
        Save(item, DownloadStage.DeleteFailed, message + " 删除未完成，点击删除可重试。",
            item.Checkpoint with { DeletionRemainingPaths = paths.Where(PathMayRemain).ToArray() });
    }
}
