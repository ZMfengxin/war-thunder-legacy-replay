using WTReplay.Infrastructure;

internal static partial class HistoryMaintenanceSelfTests
{
    private static void CheckSteamDownloadConnection(string fixture)
    {
        string root = Path.Combine(fixture, "content-connection");
        string logs = Directory.CreateDirectory(Path.Combine(root, "logs")).FullName;
        string current = Path.Combine(logs, "content_log.txt");
        string previous = Path.Combine(logs, "content_log.previous.txt");
        var started = new DateTime(2026, 12, 5, 14, 42, 5, DateTimeKind.Local);
        var original = new SteamSession(101, started.ToUniversalTime().Ticks);
        var restarted = new SteamSession(102, started.AddHours(7).ToUniversalTime().Ticks);
        const string failure = "[2026-12-05 15:03:13] No target sources connected\n";
        const string recovered = "[2026-12-05 15:04:00] HTTPS (SteamCache,67) - server: /depot/236394/manifest/123/5/456 - manifest request received 200 (OK) HTTP response\n";

        Check(!SteamDownloadConnection.NeedsRestart(root, original), "Missing Steam logs were treated as a source failure.");
        File.WriteAllText(current, failure);
        Check(SteamDownloadConnection.NeedsRestart(root, original), "Current-process source exhaustion was ignored.");
        Check(!SteamDownloadConnection.NeedsRestart(root, restarted), "A previous process blocked the restarted Steam session.");

        File.AppendAllText(current, "[2026-12-05 15:03:58] stats: (CDN,31): 204922000 Bytes, 27 sec\n"
            + "[2026-12-05 15:03:59] Created download interface of type 'SteamCache' (7) to host server\n");
        Check(SteamDownloadConnection.NeedsRestart(root, original), "Historical transfer statistics or interface creation cleared the source failure.");
        File.AppendAllText(current, recovered);
        Check(!SteamDownloadConnection.NeedsRestart(root, original), "A successful content request did not clear the warning.");
        File.AppendAllText(current, "[2026-12-05 15:04:00] No target sources connected\n");
        Check(SteamDownloadConnection.NeedsRestart(root, original), "A later failure within the same second was ignored.");

        File.Move(current, previous);
        File.WriteAllText(current, "[2026-12-05 15:05:00] Moving to source priority class '7'\n");
        Check(SteamDownloadConnection.NeedsRestart(root, original), "Log rotation lost the unresolved source failure.");
        File.AppendAllText(current, recovered.Replace("15:04:00", "15:06:00"));
        Check(!SteamDownloadConnection.NeedsRestart(root, original), "A recovered current log was overridden by its rotated predecessor.");
        File.WriteAllText(previous, recovered.Replace("15:04:00", "15:07:00"));
        File.WriteAllText(current, failure);
        Check(!SteamDownloadConnection.NeedsRestart(root, original), "Out-of-order log files overrode newer recovery evidence.");

        File.WriteAllText(previous, failure);
        using (new FileStream(current, FileMode.Open, FileAccess.Write, FileShare.None))
            Check(!SteamDownloadConnection.NeedsRestart(root, original), "An unreadable active log caused a false restart requirement.");
        File.WriteAllText(previous, "");
        File.WriteAllText(current, "No target sources connected\n[invalid date stamp] No target sources connected\n"
            + "[2026-12-05 14:00:00] No target sources connected\n");
        Check(!SteamDownloadConnection.NeedsRestart(root, original), "Malformed or pre-session lines were accepted as current failures.");
        File.WriteAllText(current, new string('x', 300 * 1024) + "\n" + failure);
        Check(SteamDownloadConnection.NeedsRestart(root, original), "Reading a bounded log tail lost the newest failure.");

        var disconnected = SteamConsole.Observe(
            ["Depot download failed : Failed downloading 1 manifests (No connection)"], 236394, "123", exclusiveRequest: true);
        Check(disconnected.Error is not null && !disconnected.Began,
            "A metadata probe could not settle a failure before the transfer began.");
        Console.WriteLine("PASS Steam content source failure, recovery, process restart, log rotation and bounded shared reads");
    }
}
