using WTReplay.Core;
using WTReplay.Infrastructure;

if (args.Length == 2 && args[0] == "--maintain-history")
    return await HistoricalCatalogMaintenance.RunAsync(args[1]);

if (args.Length == 3 && args[0] == "--scan-history")
{
    try
    {
        var scan = SteamHistoryBuildCatalog.ScanDetailed(args[1]);
        var merged = HistoricalBuildCatalog.MergeAndSave(args[2], scan.Candidates);
        Console.WriteLine($"已读取 {scan.ScannedFiles.Count} 份 Steam 日志，发现 {scan.Candidates.Count} 个双 Depot Build，历史目录共 {merged.Count} 条。");
        foreach (string warning in scan.Warnings) Console.WriteLine(warning);
        return 0;
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
        or ArgumentException or InvalidOperationException)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

if (args.Length == 3 && args[0] == "--merge-history")
{
    try
    {
        var verified = HistoricalBuildCatalog.Load(args[2]);
        var merged = HistoricalBuildCatalog.MergeAndSave(args[1], verified);
        Console.WriteLine($"已合并历史目录，当前包含 {merged.Count} 条记录，其中 {merged.Count(candidate => candidate.Status == HistoricalBuildResolutionStatus.Verified)} 条版号已核实。");
        return 0;
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
        or ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

if (args.Length == 6 && args[0] == "--verify-history-date")
{
    try
    {
        if (!DateOnly.TryParseExact(args[4], "yyyy-MM-dd", out var targetDate)
            || !int.TryParse(args[5], out int maximumCandidates) || maximumCandidates is < 1 or > 32)
            throw new ArgumentException("目标日期必须使用 yyyy-MM-dd，批量数必须为 1–32。");

        var catalog = HistoricalBuildCatalog.Load(args[1]);
        var candidates = catalog.Where(candidate =>
                candidate.Status is HistoricalBuildResolutionStatus.Discovered
                    or HistoricalBuildResolutionStatus.RetryableFailure)
            .OrderBy(candidate => Math.Abs((long)candidate.RecordedOn.DayNumber - targetDate.DayNumber))
            .ThenBy(candidate => candidate.RecordedOn)
            .Take(maximumCandidates).ToArray();
        var repository = new LibraryRepository(Path.Combine(Path.GetFullPath(args[3]), ".history-source.db"));
        var downloader = new DownloadService(repository);
        downloader.SetSteamPath(args[2]);
        var result = await downloader.VerifyHistoricalBuildsAsync(args[1],
            Path.Combine(Path.GetFullPath(args[3]), "acquisition"), candidates);

        foreach (var candidate in result)
            Console.WriteLine($"{candidate.RecordedOn:yyyy-MM-dd} / Build {candidate.BuildId}："
                + $"{candidate.Status}，版号 {candidate.GameVersion ?? "未识别"}，{candidate.Detail ?? candidate.SourceEvidence}");
        return 0;
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
        or ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

if (args.Length == 2 && args[0] == "--self-test")
{
    try
    {
        HistoryMaintenanceSelfTests.Run(args[1]);
        return 0;
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
        or System.Text.Json.JsonException or InvalidOperationException)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

Console.Error.WriteLine("用法：HistoryMaintenance --scan-history <Steam 根目录> <历史目录.json>");
Console.Error.WriteLine("或：HistoryMaintenance --merge-history <目标目录.json> <已核实目录.json>");
Console.Error.WriteLine("或：HistoryMaintenance --maintain-history <增量维护参数.json>");
Console.Error.WriteLine("或：HistoryMaintenance --verify-history-date <目录.json> <Steam 程序> <隔离资料目录> <目标日期> <批量数>");
Console.Error.WriteLine("或：HistoryMaintenance --self-test <隔离测试目录>");
return 2;
