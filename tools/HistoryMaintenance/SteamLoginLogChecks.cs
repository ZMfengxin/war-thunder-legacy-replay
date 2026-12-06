using System.Globalization;
using WTReplay.Infrastructure;

internal static partial class HistoryMaintenanceSelfTests
{
    private static void CheckSteamLoginLog(string fixture)
    {
        string root = Path.Combine(fixture, "steam-login");
        string logs = Directory.CreateDirectory(Path.Combine(root, "logs")).FullName;
        string current = Path.Combine(logs, "connection_log.txt");
        string previous = Path.Combine(logs, "connection_log.previous.txt");
        DateTime started = DateTime.Today.AddDays(-2).AddMilliseconds(500);
        var session = new SteamSession(101, started.ToUniversalTime().Ticks);
        var restarted = new SteamSession(102, started.AddHours(2).ToUniversalTime().Ticks);
        string startupSecond = Timestamp(started);
        string loginAt = Timestamp(started.AddHours(1));
        string logoutAt = Timestamp(started.AddHours(1).AddMinutes(1));
        const string login = "[Logged On, 4, 27] [U:1:12345] RecvMsgClientLogOnResponse() : processing complete\n";

        string signedIn = loginAt + login;
        string signingIn = loginAt + "[Logging On, 4, 27] [U:1:12345] RecvMsgClientLogOnResponse() : [U:1:12345] 'OK'\n";
        string disconnected = loginAt + "[Logged Off, 4, 0] [U:1:12345] ConnectionDisconnected('Disconnected By Remote Host') : 'OK'\n";
        string signedOut = logoutAt + "[Logged On, 4, 27] [U:1:12345] LogOff()\n";
        string heartbeat = loginAt + "CCMInterface - received heartbeat response, connection still good\n";

        Check(!SteamLoginLog.Confirms(root, session), "Missing logs were accepted as login evidence.");
        File.WriteAllText(current, signingIn + heartbeat);
        Check(!SteamLoginLog.Confirms(root, session), "An unfinished login or heartbeat proved authentication.");
        File.AppendAllText(current, signedIn + heartbeat);
        Check(SteamLoginLog.Confirms(root, session), "Steam's completed login was not recognized.");
        Check(!SteamLoginLog.Confirms(root, restarted), "A login from a previous Steam process was reused.");
        File.AppendAllText(current, disconnected);
        Check(!SteamLoginLog.Confirms(root, session), "A later disconnect in the same second left login confirmed.");
        File.AppendAllText(current, signingIn + signedIn);
        Check(SteamLoginLog.Confirms(root, session), "A successful reconnect did not restore confirmation.");
        File.AppendAllText(current, signedOut);
        Check(!SteamLoginLog.Confirms(root, session), "Explicit logoff left login confirmed.");

        File.WriteAllText(previous, signedIn);
        File.WriteAllText(current, heartbeat);
        Check(SteamLoginLog.Confirms(root, session), "Log rotation lost a login from the same process.");
        using (new FileStream(current, FileMode.Open, FileAccess.Write, FileShare.None))
            Check(!SteamLoginLog.Confirms(root, session), "An archived login was accepted while the active log was unreadable.");
        File.AppendAllText(current, signedOut);
        Check(!SteamLoginLog.Confirms(root, session), "An archived login overrode a sign-out in the active log.");

        File.WriteAllText(previous, "");
        File.WriteAllText(current, startupSecond + login + Timestamp(DateTime.Today.AddDays(1)) + login
            + "[invalid timer mark!] " + login);
        Check(!SteamLoginLog.Confirms(root, session), "A startup-second, future, or malformed record was treated as a current login.");
        File.WriteAllText(current, new string('x', 5 * 1024 * 1024) + "\n" + signedIn);
        Check(SteamLoginLog.Confirms(root, session), "The bounded read dropped the current login at the end of a large log.");
        Console.WriteLine("PASS Steam login fallback guards process lifetime, authenticated reconnect, logout, and log rotation");

        static string Timestamp(DateTime time) => time.ToString("'['yyyy-MM-dd HH:mm:ss'] '", CultureInfo.InvariantCulture);
    }
}
