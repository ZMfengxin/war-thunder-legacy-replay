using System.Globalization;

namespace WTReplay.Infrastructure;

internal static class SteamDownloadConnection
{
    internal const string FailureMessage = "Steam 当前下载源连接失效（No target sources connected）。请在 Steam 菜单中选择“退出”，重新打开 Steam 后点击“继续”。";
    private const int TailBytes = 256 * 1024;

    internal static bool NeedsRestart(string steamRoot, SteamSession session)
    {
        // Steam logs survive restarts. Only use evidence from the current process.
        DateTime started = new DateTime(session.StartedUtcTicks, DateTimeKind.Utc).ToLocalTime();
        started = started.AddTicks(-(started.Ticks % TimeSpan.TicksPerSecond));
        DateTime latest = DateTime.MinValue;
        bool failed = false;
        foreach (string name in new[] { "content_log.previous.txt", "content_log.txt" })
        {
            try
            {
                using var stream = new FileStream(Path.Combine(steamRoot, "logs", name), FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                stream.Position = Math.Max(0, stream.Length - TailBytes);
                using var reader = new StreamReader(stream);
                if (stream.Position > 0) _ = reader.ReadLine();
                while (reader.ReadLine() is string line)
                {
                    if (line.Length < 23 || line[0] != '[' || line[20] != ']'
                        || !DateTime.TryParseExact(line.AsSpan(1, 19), "yyyy-MM-dd HH:mm:ss",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)
                        || timestamp < started || timestamp < latest) continue;
                    string message = line[22..];
                    if (message == "No target sources connected")
                    {
                        latest = timestamp;
                        failed = true;
                    }
                    else if (message.Contains(" - manifest request received 200 (OK) HTTP response", StringComparison.Ordinal))
                    {
                        // A successful content request proves that this process recovered.
                        latest = timestamp;
                        failed = false;
                    }
                }
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // An unreadable log is unknown state, not proof of a connection failure.
                if (name == "content_log.txt") return false;
            }
        }
        return failed;
    }
}
