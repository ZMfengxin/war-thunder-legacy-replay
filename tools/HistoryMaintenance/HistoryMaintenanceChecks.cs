using WTReplay.Core;

internal static partial class HistoryMaintenanceSelfTests
{
    private static async Task CheckHistoryCacheImport(string fixture, BuildSpec build, string steamRoot,
        string yupRoot, byte[] yup)
    {
        string root = Directory.CreateDirectory(Path.Combine(fixture, "maintenance")).FullName;
        var candidate = new HistoricalBuildCandidate
        {
            BuildId = build.Id, ProgramManifest = build.ProgramManifest, ResourceManifest = build.ResourceManifest,
            RecordedOn = build.SteamRecordedOn ?? throw new InvalidDataException("Fixture date missing."), SourceEvidence = "regression"
        };
        var options = new HistoricalCatalogMaintenance.Options
        {
            CatalogPath = Path.Combine(root, "history.json"), SourceRoot = Path.Combine(root, "cache"),
            StateDirectory = root, SteamExe = "unused-steam.exe", CacheOnly = true,
            CacheRoots = [steamRoot, yupRoot]
        };
        HistoricalBuildCatalog.MergeAndSave(options.CatalogPath, [candidate]);
        string source = Path.Combine(yupRoot, "warthunder.yup");
        File.WriteAllBytes(source, new byte[yup.Length]);
        await HistoricalCatalogMaintenance.ImportCacheAsync(options, new Dictionary<string, string>(), default);
        Check(HistoricalBuildCatalog.Load(options.CatalogPath).Single().Status == HistoricalBuildResolutionStatus.Discovered,
            "A same-sized corrupt YUP was imported as verified.");
        File.WriteAllBytes(source, yup);
        var claim = candidate with { GameVersion = build.GameVersion, Status = HistoricalBuildResolutionStatus.Verified };
        var claims = HistoricalCatalogMaintenance.VerifiedVersions([claim]);
        await HistoricalCatalogMaintenance.ImportCacheAsync(options, claims, default);
        Check(HistoricalBuildCatalog.Load(options.CatalogPath).Single().GameVersion == build.GameVersion
            && File.ReadAllBytes(Path.Combine(options.SourceRoot, "yup", build.Id, "warthunder.yup")).SequenceEqual(yup),
            "A verified cache from a different directory was not bound to the exact Build.");
        await HistoricalCatalogMaintenance.ImportCacheAsync(options, claims, default);
        Check(HistoricalBuildCatalog.Load(options.CatalogPath).Count == 1, "Incremental import duplicated a Build.");
        try
        {
            _ = HistoricalCatalogMaintenance.VerifiedVersions([claim, claim with { GameVersion = "9.0.0.1" }]);
            throw new Exception("Conflicting verified versions were silently merged.");
        }
        catch (InvalidDataException) { }
        try
        {
            await HistoricalCatalogMaintenance.ImportCacheAsync(options,
                HistoricalCatalogMaintenance.VerifiedVersions([claim with { GameVersion = "9.0.0.1" }]), default);
            throw new Exception("A claimed version that disagreed with the exact YUP was accepted.");
        }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS history cache import, SHA-1, cross-directory reuse, idempotency and version conflicts");
    }
}
