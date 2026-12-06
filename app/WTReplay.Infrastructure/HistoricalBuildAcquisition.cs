using WTReplay.Core;

namespace WTReplay.Infrastructure;

public sealed record HistoricalBuildVerificationProgress(
    int Completed, int Total, string BuildId, HistoricalBuildResolutionStatus? Status, string Message);

public sealed record SteamBackgroundLogin(string Message, string? ChallengeUrl = null);

public sealed partial class DownloadService
{
    public async Task<IReadOnlyList<HistoricalBuildCandidate>> VerifyHistoricalBuildsAsync(
        string catalogPath, string sourceRoot, IReadOnlyList<HistoricalBuildCandidate> candidates,
        CancellationToken cancellationToken = default, IProgress<HistoricalBuildVerificationProgress>? progress = null,
        IProgress<SteamBackgroundLogin>? loginProgress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRoot);
        string root = Path.GetFullPath(sourceRoot);
        Directory.CreateDirectory(root);
        await using var lease = new FileStream(DepotManifest.SafePath(root, ".verification.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        loginProgress?.Report(new("正在复用已登录的 Steam 客户端，自动核对历史版本…"));
        var source = new SteamDesktopMetadataSource(this, root);
        return await HistoricalBuildVerifier.VerifyAsync(catalogPath, candidates, source, cancellationToken, progress,
            maximumConcurrency: 1)
            .ConfigureAwait(false);
    }

    public string GetSteamBackgroundSetupPath() =>
        (FindSteam() ?? throw new IOException("找不到 Steam，请先在设置中选择 steam.exe。")).BackgroundSetupPath;

    // Called only after the user confirms the exact path in the desktop setup dialog.
    public string EnableSteamBackgroundConnection()
    {
        string path = GetSteamBackgroundSetupPath();
        if (!File.Exists(path))
        {
            using var marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        }
        return "Steam 后台配置文件已就绪。请从 Steam 菜单退出并重新打开 Steam，登录后再检查。";
    }
}

internal interface IHistoricalMetadataSource
{
    Task<string> ReadVersionAsync(BuildSpec build, CancellationToken cancellationToken);
}

internal sealed class SteamBackgroundUnavailableException(string message) : IOException(message);
internal sealed class SteamBuildRejectedException(string message) : IOException(message);
internal sealed class NoVersionMetadataException(string message) : IOException(message);

internal sealed class SteamDesktopMetadataSource(DownloadService downloads, string root) : IHistoricalMetadataSource
{
    public async Task<string> ReadVersionAsync(BuildSpec build, CancellationToken cancellationToken)
    {
        string steamRoot = Path.Combine(root, "steam");
        string yupRoot = Path.Combine(root, "yup");
        try
        {
            // Reuse the existing exact-manifest cache before contacting the running client.
            if (DownloadService.HasPendingHistoricalSource(root)
                || DepotManifest.TryRead(steamRoot, 236394, build.ProgramManifest) is null)
                await downloads.EnsureHistoricalManifestAsync(build, 236394, root, cancellationToken).ConfigureAwait(false);
            if (DepotManifest.TryRead(steamRoot, 236391, build.ResourceManifest) is null)
                await downloads.EnsureHistoricalManifestAsync(build, 236391, root, cancellationToken).ConfigureAwait(false);
            var package = HistoricalVersionMetadata.FindFile(steamRoot, build)
                ?? throw new NoVersionMetadataException("两个 Depot Manifest 均没有 warthunder.yup，无法核实此 Build 的版号。");
            cancellationToken.ThrowIfCancellationRequested();
            string manifestId = package.Depot == 236394 ? build.ProgramManifest : build.ResourceManifest;
            if (!await DownloadService.HasMatchingHistoricalFile(root, package.Depot, manifestId,
                package.Path, build, cancellationToken).ConfigureAwait(false))
                await downloads.AcquireHistoricalFileAsync(build, package.Depot, package.Path, root, cancellationToken)
                    .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return HistoricalVersionMetadata.ReadVersion(Path.Combine(yupRoot, build.Id, "warthunder.yup"));
        }
        catch (NoVersionMetadataException) { throw; }
        catch (SteamBackgroundUnavailableException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (error.Message.Contains("Depot download failed", StringComparison.OrdinalIgnoreCase)
                && (error.Message.Contains("manifest not available", StringComparison.OrdinalIgnoreCase)
                    || error.Message.Contains("manifest not found", StringComparison.OrdinalIgnoreCase)))
                throw new SteamBuildRejectedException(error.Message);
            throw new SteamBackgroundUnavailableException(error.Message);
        }
    }
}

internal static class HistoricalBuildVerifier
{
    internal static async Task<IReadOnlyList<HistoricalBuildCandidate>> VerifyAsync(
        string catalogPath, IReadOnlyList<HistoricalBuildCandidate> candidates, IHistoricalMetadataSource source,
        CancellationToken cancellationToken, IProgress<HistoricalBuildVerificationProgress>? progress,
        int maximumConcurrency = 3)
    {
        var results = new List<HistoricalBuildCandidate>(candidates.Count);
        using var batch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var gate = new object();
        SteamBackgroundUnavailableException? unavailable = null;
        try
        {
            await Parallel.ForEachAsync(candidates, new ParallelOptions
            {
                MaxDegreeOfParallelism = maximumConcurrency,
                CancellationToken = batch.Token
            }, async (candidate, token) =>
            {
                lock (gate)
                    progress?.Report(new(results.Count, candidates.Count, candidate.BuildId, null,
                        $"已处理 {results.Count}/{candidates.Count} 个，正在后台核对 Build {candidate.BuildId}。"));

                HistoricalBuildCandidate resolved;
                try
                {
                    string version = await source.ReadVersionAsync(new BuildSpec
                    {
                        Id = candidate.BuildId,
                        ProgramManifest = candidate.ProgramManifest,
                        ResourceManifest = candidate.ResourceManifest
                    }, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    resolved = candidate with
                    {
                        GameVersion = version,
                        Status = HistoricalBuildResolutionStatus.Verified,
                        Detail = "两个 Steam Depot Manifest 与 warthunder.yup 已校验。"
                    };
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (SteamBackgroundUnavailableException error)
                {
                    lock (gate)
                    {
                        unavailable ??= error;
                        batch.Cancel();
                    }
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                    or InvalidDataException or InvalidOperationException or ArgumentException)
                {
                    resolved = candidate with
                    {
                        Status = error switch
                        {
                            NoVersionMetadataException => HistoricalBuildResolutionStatus.NoVersionMetadata,
                            SteamBuildRejectedException => HistoricalBuildResolutionStatus.SteamRejected,
                            _ => HistoricalBuildResolutionStatus.RetryableFailure
                        },
                        Detail = error.Message
                    };
                }

                lock (gate)
                {
                    if (batch.IsCancellationRequested) return;
                    HistoricalBuildCatalog.MergeAndSave(catalogPath, [resolved]);
                    results.Add(resolved);
                    progress?.Report(new(results.Count, candidates.Count, candidate.BuildId, resolved.Status,
                        $"已处理 {results.Count}/{candidates.Count} 个，Build {candidate.BuildId} "
                            + (resolved.Status == HistoricalBuildResolutionStatus.Verified
                                ? $"版号为 {resolved.GameVersion}。" : $"核对未完成。{resolved.Detail}")));
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (batch.IsCancellationRequested) { }
        if (unavailable is not null && !cancellationToken.IsCancellationRequested) throw unavailable;
        return results;
    }
}
