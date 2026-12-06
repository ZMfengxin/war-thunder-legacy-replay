using System.Globalization;

namespace WTReplay.Infrastructure;

internal static class SteamLoginLog
{
    private const int TailBytes = 4 * 1024 * 1024;

    internal static bool Confirms(string steamRoot, SteamSession session)
    {
        var startedUtc = new DateTime(session.StartedUtcTicks, DateTimeKind.Utc);
        string logs = Path.Combine(steamRoot, "logs");
        try
        {
            // Steam rotates this log. Consult the archive only if the active log is readable
            // and has no later state change for this process.
            bool? active = ReadState(Path.Combine(logs, "connection_log.txt"), startedUtc);
            if (active.HasValue) return active.Value;

            string previous = Path.Combine(logs, "connection_log.previous.txt");
            return File.GetLastWriteTimeUtc(previous) >= startedUtc.AddSeconds(-1)
                && ReadState(previous, startedUtc) == true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool? ReadState(string path, DateTime startedUtc)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long offset = Math.Max(0, stream.Length - TailBytes);
        stream.Position = offset;
        using var reader = new StreamReader(stream);
        if (offset > 0) _ = reader.ReadLine();

        DateTime started = startedUtc.ToLocalTime();
        DateTime startSecond = started.AddTicks(-(started.Ticks % TimeSpan.TicksPerSecond));
        DateTime now = DateTime.Now;
        bool? state = null;
        while (reader.ReadLine() is string line)
        {
            if (line.Length < 23 || line[0] != '[' || line[20] != ']' || line[21] != ' ') continue;
            var message = line.AsSpan(22);
            bool loggedOn = message.StartsWith("[Logged On, ", StringComparison.Ordinal)
                && message.EndsWith("] RecvMsgClientLogOnResponse() : processing complete", StringComparison.Ordinal);
            if (!loggedOn && !IsSignedOut(message)) continue;
            if (!DateTime.TryParseExact(line.AsSpan(1, 19), "yyyy-MM-dd HH:mm:ss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)
                || timestamp < startSecond || timestamp > now) continue;

            // A login on the startup second could belong to a Steam process that just exited.
            state = loggedOn && timestamp >= started;
        }
        return state;
    }

    private static bool IsSignedOut(ReadOnlySpan<char> message) =>
        message.StartsWith("[Logged Off, ", StringComparison.Ordinal)
        || message.StartsWith("[Logging Off, ", StringComparison.Ordinal)
        || message.StartsWith("[Connecting, ", StringComparison.Ordinal)
        || message.StartsWith("[Connected, ", StringComparison.Ordinal)
        || message.StartsWith("[Logging On, ", StringComparison.Ordinal)
        || message.EndsWith("] LogOff()", StringComparison.Ordinal);
}
