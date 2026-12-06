using System.Collections.Concurrent;
using System.Globalization;
using SteamKit2;
using SteamKit2.Authentication;
using WTReplay.Core;

namespace WTReplay.Infrastructure;

internal sealed class SteamBackgroundMetadataSource : IHistoricalMetadataSource, IAsyncDisposable
{
    private readonly string root;
    private readonly SteamBackgroundSession session;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> cacheLocks = new(StringComparer.Ordinal);

    internal SteamBackgroundMetadataSource(string root, IProgress<SteamBackgroundLogin>? progress)
    {
        this.root = Path.GetFullPath(root);
        session = new SteamBackgroundSession(root, progress);
    }

    public async Task<string> ReadVersionAsync(BuildSpec build, CancellationToken token)
    {
        ValidateId(build.Id);
        ValidateId(build.ProgramManifest);
        ValidateId(build.ResourceManifest);
        var buildGate = cacheLocks.GetOrAdd("build-" + build.Id, _ => new SemaphoreSlim(1));
        await buildGate.WaitAsync(token).ConfigureAwait(false);
        try { return await ReadVersionCoreAsync(build, token).ConfigureAwait(false); }
        finally { buildGate.Release(); }
    }

    private async Task<string> ReadVersionCoreAsync(BuildSpec build, CancellationToken token)
    {
        try
        {
            await EnsureManifestAsync(236394, build.ProgramManifest, token).ConfigureAwait(false);
            await EnsureManifestAsync(236391, build.ResourceManifest, token).ConfigureAwait(false);
            // Both manifests must be present before deciding whether this build has version metadata.
            var package = HistoricalVersionMetadata.FindFile(Path.Combine(root, "steam"), build)
                ?? throw new NoVersionMetadataException("两个 Depot Manifest 均没有 warthunder.yup，无法核实此 Build 的版号。");
            string manifestId = package.Depot == 236394 ? build.ProgramManifest : build.ResourceManifest;
            var manifest = SteamKit2.DepotManifest.LoadFromFile(ManifestPath(package.Depot, manifestId))
                ?? throw new InvalidDataException("缓存的 Steam Manifest 无法读取。");
            var file = manifest.Files?.SingleOrDefault(entry =>
                Normalize(entry.FileName).Equals(Normalize(package.Path), StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("缓存的 Steam Manifest 缺少对应的版号文件。");
            if (file.TotalSize is 0 or > 64 * 1024 * 1024 || file.FileHash.Length != 20)
                throw new InvalidDataException("Steam 版号文件大小或摘要无效。");

            string directory = DepotManifest.SafePath(root, Path.Combine("yup", build.Id));
            Directory.CreateDirectory(directory);
            string target = DepotManifest.SafePath(directory, "warthunder.yup");
            var expected = new DepotFile("warthunder.yup", (long)file.TotalSize, file.FileHash);
            if (!await expected.MatchesAsync(directory, token).ConfigureAwait(false))
            {
                string temporary = DepotManifest.SafePath(directory, "warthunder.yup.partial");
                try
                {
                    await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write,
                        FileShare.None, 64 * 1024, FileOptions.Asynchronous))
                    {
                        ulong offset = 0;
                        foreach (var chunk in file.Chunks.OrderBy(chunk => chunk.Offset))
                        {
                            token.ThrowIfCancellationRequested();
                            if (chunk.Offset != offset || chunk.UncompressedLength > file.TotalSize - offset)
                                throw new InvalidDataException("Steam 版号文件分块范围无效。");
                            byte[] bytes = await session.DownloadChunkAsync(package.Depot, chunk, token).ConfigureAwait(false);
                            await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                            offset += (ulong)bytes.Length;
                        }
                        if (offset != file.TotalSize) throw new InvalidDataException("Steam 版号文件不完整。");
                    }
                    var downloaded = new DepotFile("warthunder.yup.partial", (long)file.TotalSize, file.FileHash);
                    if (!await downloaded.MatchesAsync(directory, token).ConfigureAwait(false))
                        throw new InvalidDataException("Steam 版号文件的 SHA-1 校验未通过。");
                    token.ThrowIfCancellationRequested();
                    File.Move(temporary, target, overwrite: true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            token.ThrowIfCancellationRequested();
            return HistoricalVersionMetadata.ReadVersion(target);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is TimeoutException or AsyncJobFailedException or HttpRequestException
            or SteamKitWebRequestException or AuthenticationException or OperationCanceledException)
        {
            throw new SteamBackgroundUnavailableException("Steam 后台请求失败或超时，已停止本批核对，请检查网络后重试。");
        }
    }

    private async Task EnsureManifestAsync(uint depot, string id, CancellationToken token)
    {
        string target = ManifestPath(depot, id);
        var gate = cacheLocks.GetOrAdd(target, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (IsValidManifest(target, depot, id)) return;
            var manifest = await session.DownloadManifestAsync(depot, ulong.Parse(id, CultureInfo.InvariantCulture), token)
                .ConfigureAwait(false);
            if (manifest.DepotID != depot || manifest.ManifestGID != ulong.Parse(id, CultureInfo.InvariantCulture)
                || manifest.FilenamesEncrypted)
                throw new InvalidDataException("Steam 返回了编号不匹配或未解密的 Manifest。");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string temporary = target + ".partial";
            try
            {
                manifest.SaveToFile(temporary);
                if (!IsValidManifest(temporary, depot, id))
                    throw new InvalidDataException("Steam Manifest 校验未通过。");
                token.ThrowIfCancellationRequested();
                File.Move(temporary, target, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        finally { gate.Release(); }
    }

    private static bool IsValidManifest(string path, uint depot, string id)
    {
        if (!File.Exists(path)) return false;
        try
        {
            if (new FileInfo(path).Length is <= 0 or > 64 * 1024 * 1024) return false;
            _ = DepotManifest.Parse(File.ReadAllBytes(path), depot, ulong.Parse(id, CultureInfo.InvariantCulture));
            return true;
        }
        catch (InvalidDataException) { return false; }
    }

    private string ManifestPath(uint depot, string id) =>
        DepotManifest.SafePath(root, Path.Combine("steam", "depotcache", $"{depot}_{id}.manifest"));

    private static string Normalize(string path) => path.Replace('\\', '/');

    private static void ValidateId(string id)
    {
        if (id.Length is 0 or > 20 || !id.All(char.IsAsciiDigit)
            || !ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) || value == 0)
            throw new InvalidDataException("历史 Build 或 Manifest 编号无效。");
    }

    public async ValueTask DisposeAsync()
    {
        await session.DisposeAsync().ConfigureAwait(false);
        foreach (var gate in cacheLocks.Values) gate.Dispose();
    }
}
