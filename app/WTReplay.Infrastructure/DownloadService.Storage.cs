using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WTReplay.Core;

namespace WTReplay.Infrastructure;

public sealed record StorageCleanupPreview(string Path, long Bytes, int FileCount)
{
    internal string Fingerprint { get; init; } = "";
}

public sealed partial class DownloadService
{
    public Task SetHistoryHiddenAsync(string jobId, bool hidden) => Task.Run(() => ControlQueue(() =>
    {
        var item = GetFinishedJob(jobId);
        if (item.Checkpoint.HistoryHidden == hidden) return;
        var job = item.Job with { HistoryHidden = hidden };
        repository.SaveJob(job, item.Checkpoint with { HistoryHidden = hidden });
    }));

    public Task<StorageCleanupPreview?> PreviewStagingCleanupAsync(string jobId) => Task.Run(() =>
        InspectRemoval(WorkDirectory(GetFinishedJob(jobId))));

    public Task CleanStagingAsync(string jobId, StorageCleanupPreview preview) => Task.Run(() =>
    {
        using var lease = AcquireRunner() ?? throw new IOException("下载队列正在使用资料库，请等当前步骤结束后再清理。");
        var item = GetFinishedJob(jobId);
        string directory = WorkDirectory(item);
        RequireMatchingPreview(directory, preview);
        ControlQueue(() =>
        {
            var latest = GetFinishedJob(jobId);
            // A partial deletion must not leave a completed depot pointing to files that may no longer exist.
            repository.SaveJob(latest.Job, latest.Checkpoint with { CompletedDepots = [] });
        });
        Directory.Delete(WorkDirectory(item), recursive: true);
    });

    public Task<StorageCleanupPreview?> PreviewUninstallAsync(string clientPath) => Task.Run(() =>
    {
        var item = FindRegisteredInstallation(clientPath);
        string directory = GetUninstallDirectory(item);
        return InspectRemoval(directory);
    });

    public Task UninstallAsync(string clientPath, StorageCleanupPreview preview) => Task.Run(() =>
    {
        using var lease = AcquireRunner() ?? throw new IOException("下载队列正在使用资料库，请等当前步骤结束后再卸载。");
        var item = FindRegisteredInstallation(clientPath);
        string directory = GetUninstallDirectory(item);
        string detached = DetachedClientDirectory(item);
        if (Directory.Exists(detached)) throw new IOException("此任务仍有上次卸载的文件。请在下载任务中删除此任务，清理后再安装。");
        RequireMatchingPreview(directory, preview);
        ControlQueue(() =>
        {
            var latest = FindRegisteredInstallation(directory);
            EnsureClientNotRunning(directory);
            Directory.CreateDirectory(Path.GetDirectoryName(detached)!);
            // The persisted intent lets startup reconcile a crash between the move and database commit.
            repository.SaveJob(latest.Job, latest.Checkpoint with { UninstallPending = true });
            try { Directory.Move(directory, detached); }
            catch (Exception error) when (IsOperational(error))
            {
                if (Directory.Exists(directory) && !Directory.Exists(detached))
                    repository.SaveJob(latest.Job, latest.Checkpoint);
                throw;
            }
            MarkUninstalled(latest, directory, "客户端已卸载。可手动选择此版本重新安装。");
        });
        try
        {
            detached = DetachedClientDirectory(item);
            var remaining = InspectRemoval(detached);
            if (remaining?.Fingerprint != preview.Fingerprint)
                throw new IOException("卸载后的目录内容已发生变化。");
            Directory.Delete(detached, recursive: true);
        }
        catch (Exception error) when (IsOperational(error))
        {
            throw new IOException("客户端已卸载。若要释放剩余空间，请在下载任务中删除此任务。" + error.Message, error);
        }
    });

    private SavedJob GetFinishedJob(string id)
    {
        var item = FindJob(id);
        if (item.Job.Stage is not (DownloadStage.Ready or DownloadStage.Failed or DownloadStage.Cancelled or DownloadStage.Uninstalled)
            || item.Checkpoint.Pending is not null || item.Checkpoint.CancellationRequested || item.Checkpoint.UninstallPending)
            throw new IOException("任务仍有待处理的步骤，请稍后再操作。");
        return item;
    }

    private SavedJob FindRegisteredInstallation(string path) => repository.ReadQueue().FirstOrDefault(item =>
        item.Job.Stage is (DownloadStage.Ready or DownloadStage.Failed) && item.Job.Directory is string directory
        && SteamInstallation.SamePath(directory, path) && item.Checkpoint.Pending is null && !item.Checkpoint.CancellationRequested
        && !item.Checkpoint.UninstallPending)
        ?? throw new IOException("找不到此目录对应的托管安装记录。");

    private static string GetUninstallDirectory(SavedJob item)
    {
        ValidateBuild(item.Job.Build);
        string directory = MaintenancePath(item, Path.GetFileName(InstallDirectory(item)));
        if (item.Job.Directory is null || !SteamInstallation.SamePath(item.Job.Directory, directory))
            throw new IOException("客户端目录与托管安装记录不一致。");
        if (!Directory.Exists(directory)) return directory;
        string marker = DepotManifest.SafePath(directory, ".wtreplay-install.json");
        if (!File.Exists(marker)) throw new IOException("此客户端缺少托管安装标记，无法确认目录归属。");
        var saved = JsonSerializer.Deserialize<InstallMarker>(File.ReadAllText(marker));
        var build = item.Job.Build;
        if (saved?.Identity is not BuildInstallIdentity identity || saved.Job != item.Job.Id || saved.Build != build.Id
            || saved.Program != build.ProgramManifest || saved.Resource != build.ResourceManifest
            || identity.BuildId != build.Id || identity.GameVersion != build.GameVersion || identity.Profile != build.Profile
            || identity.ProgramManifest != build.ProgramManifest || identity.ResourceManifest != build.ResourceManifest
            || build.Profile != WTReplay.ClientCatalog.FullProfile || !string.IsNullOrEmpty(identity.ProfileManifestSha256))
            throw new IOException("客户端的托管安装标记与任务不一致。");
        EnsureClientNotRunning(directory);
        return directory;
    }

    private void ReconcileUninstall(SavedJob item)
    {
        try
        {
            ControlQueue(() =>
            {
                string final = InstallDirectory(item);
                string detached = DetachedClientDirectory(item);
                if (!Directory.Exists(final) && Directory.Exists(detached))
                    MarkUninstalled(item, final, "客户端已卸载。可在下载任务中删除此任务，清理剩余文件。");
                else
                    repository.SaveJob(item.Job, item.Checkpoint with { UninstallPending = false });
            });
        }
        catch (Exception error) when (IsOperational(error))
        {
            Save(item, item.Job.Stage, error.Message, item.Checkpoint);
        }
    }

    private void MarkUninstalled(SavedJob item, string path, string message)
    {
        var job = item.Job with
        {
            Stage = DownloadStage.Uninstalled, Message = message, Progress = null, Directory = null,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        repository.SaveUninstalledJob(job, new JobCheckpoint { HistoryHidden = item.Checkpoint.HistoryHidden }, path);
        JobChanged?.Invoke(job);
    }

    private void ReconcileLegacyAutomaticReinstall(string id)
    {
        var item = FindJob(id);
        if (!item.IsLegacyAutomaticReinstall) return;
        try
        {
            ValidateBuild(item.Job.Build);
            string final = InstallDirectory(item);
            if (Directory.Exists(final) && ReadMarker(final, item) is InstalledClient restored)
                Publish(item, final, restored);
            else MarkUninstalled(item, final, "安装目录已移除。可手动选择此版本重新安装。");
        }
        catch (Exception error) when (IsOperational(error))
        {
            Save(item, DownloadStage.Failed, error.Message, item.Checkpoint);
        }
    }

    private static string WorkDirectory(SavedJob item)
    {
        if (!Guid.TryParseExact(item.Job.Id, "N", out _)) throw new IOException("下载任务的暂存目录标识无效。");
        return MaintenancePath(item, Path.Combine(".downloads", item.Job.Id));
    }

    private static string DetachedClientDirectory(SavedJob item) => DepotManifest.SafePath(WorkDirectory(item), "removed-client");

    private static string MaintenancePath(SavedJob item, string relative)
    {
        string root = NormalizeRoot(item.Root);
        for (DirectoryInfo? directory = new(root); directory is not null; directory = directory.Parent)
        {
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"资料库路径含目录联接或符号链接：{directory.FullName}");
        }
        return DepotManifest.SafePath(root, relative);
    }

    private static void EnsureClientNotRunning(string directory)
    {
        string prefix = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;
        foreach (var process in Process.GetProcessesByName("aces"))
        {
            using (process)
            {
                try
                {
                    string? executable = process.MainModule?.FileName;
                    if (executable?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
                        throw new IOException("此客户端正在运行。请先退出游戏再卸载。");
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
            }
        }
    }

    private static void RequireMatchingPreview(string directory, StorageCleanupPreview preview)
    {
        if (InspectRemoval(directory) != preview)
            throw new IOException("目录内容已发生变化。请重新查看预计空间并确认。");
    }

    private static StorageCleanupPreview? InspectRemoval(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        long bytes = 0;
        int count = 0;
        using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Inspect(directory);
        return new(directory, bytes, count) { Fingerprint = Convert.ToHexString(fingerprint.GetHashAndReset()) };

        void Inspect(string path)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"目录中含有联接或符号链接，无法安全清理：{path}");
            string relative = Path.GetRelativePath(directory, path);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                fingerprint.AppendData(Encoding.UTF8.GetBytes($"D:{relative}\0"));
                foreach (string child in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal))
                    Inspect(child);
            }
            else
            {
                var file = new FileInfo(path);
                long length = file.Length;
                count++;
                bytes = checked(bytes + length);
                fingerprint.AppendData(Encoding.UTF8.GetBytes($"F:{relative}\0{length}\0{file.LastWriteTimeUtc.Ticks}\0"));
            }
        }
    }
}
