using WTReplay.Core;

namespace WTReplay.Infrastructure;

internal static class HistoricalVersionMetadata
{
    internal static string ReadVersion(string path) => WTReplay.ClientCatalog.ReadGameVersion(path)
        ?? throw new InvalidDataException("无法从 warthunder.yup 读取游戏版号。");

    internal static (uint Depot, string Path)? FindFile(string steamRoot, BuildSpec build)
    {
        foreach (var (depot, manifestId) in new[] { (236394U, build.ProgramManifest), (236391U, build.ResourceManifest) })
        {
            DepotFile? file = DepotManifest.TryRead(steamRoot, depot, manifestId)?.Files.FirstOrDefault(candidate =>
                Path.GetFileName(candidate.Path).Equals("warthunder.yup", StringComparison.OrdinalIgnoreCase));
            if (file is not null) return (depot, file.Path);
        }
        return null;
    }
}
