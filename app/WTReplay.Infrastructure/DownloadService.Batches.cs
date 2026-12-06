using WTReplay.Core;

namespace WTReplay.Infrastructure;

public sealed partial class DownloadService
{
    // Steam truncates long filters during command parsing even when Windows accepts them.
    private const int FileFilterLimit = 450;

    private async Task DownloadMissingFiles(SteamInstallation steam, SavedJob item, string work, uint depot, string manifest,
        IReadOnlyList<DepotFile> missing, CancellationToken cancellationToken)
    {
        var batches = CreateFileBatches(missing);
        int batchNumber = 0;
        foreach (var batch in batches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfCancellationRequested(item.Job.Id);
            if (IsJobPaused(item.Job.Id)) throw new QueuePausedException();
            EnsureFreeSpace(new DriveInfo(Path.GetPathRoot(item.Root)!), batch.Sum(file => file.Size) + GiB);
            bool completed = await Begin(steam, item, work, depot, manifest, false, cancellationToken,
                fileFilter: string.Join(';', batch.Select(file => FilterPath(file.Path))),
                batchNumber: ++batchNumber, batchCount: batches.Count);
            item = FindJob(item.Job.Id);
            ThrowIfCancellationRequested(item.Job.Id);
            if (!completed) throw new IOException("当前下载批次中断，重试时将继续准备缺少的文件。");
        }
        MarkDepotComplete(item, depot);
    }

    internal static IReadOnlyList<DepotFile[]> CreateFileBatches(IEnumerable<DepotFile> missing)
    {
        var batches = new List<DepotFile[]>();
        var batch = new List<DepotFile>();
        int length = 0;
        foreach (var file in missing.OrderBy(file => file.Path, StringComparer.Ordinal))
        {
            string path = FilterPath(file.Path);
            if (path.Length > FileFilterLimit || path.Any(ch => char.IsControl(ch) || ch is ';' or '*' or '?' or '"'))
                throw new InvalidDataException($"路径不能用于 Steam 文件筛选：{path}");
            if (batch.Count > 0 && length + 1 + path.Length > FileFilterLimit)
            {
                batches.Add(batch.ToArray());
                batch.Clear();
                length = 0;
            }
            length += path.Length + (batch.Count > 0 ? 1 : 0);
            batch.Add(file);
        }
        if (batch.Count > 0) batches.Add(batch.ToArray());
        return batches;
    }

    internal DepotFile[] ReadFullBatch(SteamInstallation steam, BuildSpec build, PendingDepot pending)
    {
        ValidateBuild(build);
        string filter = ReadBatchFilter(build, pending);
        var manifest = ReadCachedManifest(steam, pending.Depot, pending.Manifest)
            ?? throw new IOException("本机缺少待恢复批次的 Steam 清单，已保留传输记录。");
        return ReadBatchFiles(manifest, filter);
    }

    private static string ReadBatchFilter(BuildSpec build, PendingDepot pending)
    {
        string depotManifest = pending.Depot switch
        {
            ProgramDepot => build.ProgramManifest,
            ResourceDepot => build.ResourceManifest,
            _ => ""
        };
        if (pending.MetadataOnly || pending.Baseline is not null || !ValidId(depotManifest) || depotManifest != pending.Manifest
            || pending.Filter is not { Length: > 0 } filter || filter.Length > FileFilterLimit || !Guid.TryParseExact(pending.TransferId, "N", out _))
            throw new InvalidDataException("Steam 下载的批次记录无效。");
        return filter;
    }

    private static DepotFile[] ReadBatchFiles(DepotManifest manifest, string filter)
    {
        var byPath = manifest.Files.ToDictionary(file => FilterPath(file.Path), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return filter.Split(';').Select(path =>
        {
            if (!seen.Add(path) || !byPath.TryGetValue(path, out var file))
                throw new InvalidDataException($"Steam 下载的批次记录含无效文件：{path}");
            return file;
        }).ToArray();
    }

    internal static async Task ReconcileFileBatch(IReadOnlyList<DepotFile> files, string transfer, string target,
        CancellationToken cancellationToken, Action<int, int>? progress = null)
    {
        // Files already moved before an interruption can be verified in the destination.
        var expectedPaths = files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(transfer))
        {
            var directories = new Stack<string>();
            directories.Push(transfer);
            while (directories.TryPop(out string? directory))
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var attributes = File.GetAttributes(path);
                    string relative = Path.GetRelativePath(transfer, path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException($"Steam 下载含有意外的目录联接或符号链接：{relative}");
                    if ((attributes & FileAttributes.Directory) != 0) directories.Push(path);
                    else if (!expectedPaths.Contains(relative))
                        throw new InvalidDataException($"Steam 下载了本批次之外的文件：{relative}");
                }
            }
        }
        Directory.CreateDirectory(target);
        int completed = 0;
        progress?.Invoke(0, files.Count);
        foreach (var file in files)
        {
            await MoveVerifiedFile(file, transfer, target, cancellationToken);
            progress?.Invoke(++completed, files.Count);
        }
    }

    internal static async Task ReconcileLegacyBaseline(IReadOnlyList<DepotFile> files, string transfer, string target,
        CancellationToken cancellationToken, Action<int, int>? progress = null)
    {
        Directory.CreateDirectory(target);
        int completed = 0;
        progress?.Invoke(0, files.Count);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await file.MatchesAsync(transfer, cancellationToken) && !await file.MatchesAsync(target, cancellationToken))
            {
                string from = DepotManifest.SafePath(transfer, file.Path);
                string to = DepotManifest.SafePath(target, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to, true);
            }
            progress?.Invoke(++completed, files.Count);
        }
    }

    private static string FilterPath(string path) => path.Replace(Path.DirectorySeparatorChar, '/');
}
