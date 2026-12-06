using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace WTReplay.Infrastructure;

public enum SteamPreflightState { Ready, NeedsSetup, Blocked }
public enum SteamSetupAction
{
    None, StartSteam, VerifyBridge, ConfigureStaging, AdjustStorage, UnknownSize, RestartSteam,
    LocateSteam, SignIn, EnableBridge, SteamBusy
}

public sealed record SteamPreflight
{
    public SteamPreflightState State { get; init; }
    public SteamSetupAction SetupAction { get; init; }
    public string Message { get; init; } = "";
    public string? SteamExePath { get; init; }
    public string? SteamOutputPath { get; init; }
    public string? CurrentOutputTarget { get; init; }
    public string? ProposedOutputTarget { get; init; }
    public long? AvailableBytes { get; init; }
    public long? RequiredBytes { get; init; }
    public bool BridgeResponded { get; init; }
}

internal sealed record SteamInstallation(string Exe, string Root)
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    internal string Output => Path.Combine(Root, "steamapps", "content", "app_236390");
    internal string ConsoleLog => Path.Combine(Root, "logs", "console_log.txt");
    internal string BackgroundSetupPath => Path.Combine(Root, SteamClientBridge.SetupFileName);

    internal static SteamInstallation? Detect(string? configuredPath)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        string? path = configuredPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            path = key?.GetValue("SteamExe") as string;
        }
        if (string.IsNullOrWhiteSpace(path))
            return null;
        path = Path.GetFullPath(path);
        return string.Equals(Path.GetFileName(path), "steam.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path)
            ? new SteamInstallation(path, Path.GetDirectoryName(path)!) : null;
    }

    internal bool HasRunningDesktop()
    {
        using var current = Process.GetCurrentProcess();
        int desktopSessionId = current.SessionId;
        foreach (var process in Process.GetProcessesByName("steam"))
        {
            using (process)
            {
                try
                {
                    if (IsDesktop(process, desktopSessionId))
                        return true;
                }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
        }
        return false;
    }

    internal void StartDesktop()
    {
        var start = new ProcessStartInfo { FileName = Exe, WorkingDirectory = Root, UseShellExecute = false };
        using var process = Process.Start(start) ?? throw new IOException("Windows 未能启动 Steam。");
    }

    internal bool HasSignedInUser() => CurrentSession() is not null;

    internal SteamBackgroundUnavailableException? GetDownloadFailure() =>
        CurrentSession() is SteamSession session && SteamDownloadConnection.NeedsRestart(Root, session)
            ? new SteamBackgroundUnavailableException(SteamDownloadConnection.FailureMessage) : null;

    internal bool IsRunningSession(SteamSession session)
    {
        try
        {
            using var process = Process.GetProcessById(session.ProcessId);
            return process.StartTime.ToUniversalTime().Ticks == session.StartedUtcTicks;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    internal SteamSession? CurrentSession()
    {
        if (!OperatingSystem.IsWindows()) return null;
        int registryPid = 0;
        bool registrySignedIn = false;
        try
        {
            using var active = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
            registryPid = active?.GetValue("pid") is int id ? id : 0;
            registrySignedIn = active?.GetValue("ActiveUser") is int user && user != 0;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }

        return ResolveSession(registryPid, registrySignedIn);
    }

    internal SteamSession? ResolveSession(int registryPid, bool registrySignedIn)
    {
        using var current = Process.GetCurrentProcess();
        int desktopSessionId = current.SessionId;
        if (registryPid > 0 && registrySignedIn)
        {
            try
            {
                using var process = Process.GetProcessById(registryPid);
                if (IsDesktop(process, desktopSessionId))
                    return new SteamSession(process.Id, process.StartTime.ToUniversalTime().Ticks);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        // An absent or stale ActiveProcess entry does not establish the login state.
        // Confirm a login made by the live Steam installation in this Windows session.
        foreach (var process in Process.GetProcessesByName("steam"))
        {
            using (process)
            {
                try
                {
                    if (!IsDesktop(process, desktopSessionId)) continue;
                    var session = new SteamSession(process.Id, process.StartTime.ToUniversalTime().Ticks);
                    if (SteamLoginLog.Confirms(Root, session) && IsRunningSession(session))
                        return session;
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }

        return null;
    }

    private bool IsDesktop(Process process, int desktopSessionId) => process.SessionId == desktopSessionId
        && GetProcessImagePath(process.Id) is string path && SamePath(path, Exe);

    internal static string? GetProcessImagePath(int processId)
    {
        using SafeProcessHandle process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process.IsInvalid) return null;

        var imagePath = new StringBuilder(32768);
        uint capacity = (uint)imagePath.Capacity;
        return QueryFullProcessImageName(process, 0, imagePath, ref capacity)
            ? imagePath.ToString()
            : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder imageName, ref uint size);

    internal IReadOnlyList<SteamGame> FindGames()
    {
        var libraryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Root };
        var libraries = Path.Combine(Root, "steamapps", "libraryfolders.vdf");
        if (File.Exists(libraries))
        {
            foreach (var child in SteamKeyValues.Read(libraries).Child("libraryfolders").Entries)
            {
                if (uint.TryParse(child.Key, out _) && child.Value.Get("path") is string path && Path.IsPathFullyQualified(path))
                    libraryPaths.Add(Path.GetFullPath(path));
            }
        }
        var games = new List<SteamGame>();
        foreach (var library in libraryPaths)
        {
            string steamapps = Path.Combine(library, "steamapps");
            string appManifest = Path.Combine(steamapps, "appmanifest_236390.acf");
            if (!File.Exists(appManifest)) continue;
            var state = SteamKeyValues.Read(appManifest).Child("AppState");
            string? folder = state.Get("installdir");
            if (state.Get("appid") != "236390" || string.IsNullOrEmpty(folder) || Path.GetFileName(folder) != folder || folder is "." or "..")
                continue;
            string path = Path.Combine(steamapps, "common", folder);
            if (!Directory.Exists(path)) continue;
            var depots = state.Child("InstalledDepots");
            var manifests = new Dictionary<uint, string>();
            foreach (var depot in depots.Entries)
            {
                if (uint.TryParse(depot.Key, out uint id) && depot.Value.Get("manifest") is string manifest
                    && ulong.TryParse(manifest, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) && value != 0)
                    manifests[id] = manifest;
            }
            games.Add(new SteamGame(path, manifests));
        }
        return games;
    }

    internal void Send(params string[] arguments) => SendAsync(arguments).GetAwaiter().GetResult();

    internal Task SendAsync(string[] arguments, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!HasSignedInUser())
            throw new IOException("请先在 Steam 桌面客户端登录，并保持 Steam 运行。");
        return SteamClientBridge.SendAsync(this, arguments, cancellationToken);
    }

    internal string? ReadOutputTarget()
    {
        var directory = new DirectoryInfo(Output);
        if (directory.LinkTarget is null)
            return directory.Exists ? directory.FullName : null;
        return directory.ResolveLinkTarget(true)?.FullName
            ?? throw new IOException("Steam 目录联接的目标无法解析。");
    }

    internal static bool SamePath(string a, string b) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
}

internal sealed record SteamSession(int ProcessId, long StartedUtcTicks);
internal sealed record SteamGame(string Directory, IReadOnlyDictionary<uint, string> Manifests);

internal sealed class SteamTransferLease : IDisposable
{
    private readonly ManualResetEventSlim ready = new();
    private readonly ManualResetEventSlim release = new();
    private readonly Thread thread;
    private bool acquired;
    private Exception? error;

    private SteamTransferLease(string root)
    {
        string identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant())));
        string name = (OperatingSystem.IsWindows() ? @"Global\" : "") + "WTReplay-Steam-" + identity;
        thread = new Thread(() => Hold(name)) { IsBackground = true };
        thread.Start();
    }

    internal static SteamTransferLease? TryAcquire(string root)
    {
        var lease = new SteamTransferLease(root);
        lease.ready.Wait();
        if (lease.acquired) return lease;
        lease.Dispose();
        if (lease.error is not null) throw new IOException("无法取得 Steam 下载目录的独占锁。", lease.error);
        return null;
    }

    private void Hold(string name)
    {
        try
        {
            using var mutex = new Mutex(false, name);
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            ready.Set();
            if (!acquired) return;
            release.Wait();
            mutex.ReleaseMutex();
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ApplicationException or WaitHandleCannotBeOpenedException)
        {
            error = failure;
            ready.Set();
        }
    }

    public void Dispose()
    {
        release.Set();
        thread.Join();
        release.Dispose();
        ready.Dispose();
    }
}

internal sealed partial class SteamKeyValues(string? value = null)
{
    private readonly Dictionary<string, SteamKeyValues> values = new(StringComparer.OrdinalIgnoreCase);
    internal IEnumerable<KeyValuePair<string, SteamKeyValues>> Entries => values;
    internal SteamKeyValues Child(string name) => values.GetValueOrDefault(name) ?? new();
    internal string? Get(string name) => values.GetValueOrDefault(name)?.Value;
    private string? Value { get; } = value;

    internal static SteamKeyValues Read(string path)
    {
        if (new FileInfo(path).Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Steam 库配置过大。");
        var tokens = Tokens().Matches(File.ReadAllText(path));
        int position = 0;
        return ReadNode(nested: false, depth: 0);

        SteamKeyValues ReadNode(bool nested, int depth)
        {
            if (depth > 24) throw new InvalidDataException("Steam 库配置层级过深。");
            var node = new SteamKeyValues();
            while (position < tokens.Count)
            {
                var key = tokens[position++];
                if (key.Value == "}" && nested) return node;
                if (!key.Groups[1].Success || position >= tokens.Count) throw new InvalidDataException("Steam 库配置格式无效。");
                var next = tokens[position++];
                node.values[Decode(key.Groups[1].Value)] = next.Value == "{" ? ReadNode(nested: true, depth + 1)
                    : next.Groups[1].Success ? new SteamKeyValues(Decode(next.Groups[1].Value))
                    : throw new InvalidDataException("Steam 库配置格式无效。");
            }
            if (nested) throw new InvalidDataException("Steam 库配置格式不完整。");
            return node;
        }
    }

    private static string Decode(string value) => value.Replace(@"\\", @"\").Replace("\\\"", "\"");

    [GeneratedRegex("\"((?:[^\"\\\\]|\\\\.)*)\"|[{}]", RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();
}

internal static partial class SteamConsole
{
    internal const string FilterCommand = "+sDepotDownloadFileFilter";
    private const string ExecCommandPrefix = "ExecCommandLine: ";

    internal static bool ObservesFilterSet(IEnumerable<string> lines, string exe, string value) =>
        lines.Any(line => MatchesFilterCommand(line, exe, value));

    internal static string? ObserveFilterQuery(IEnumerable<string> lines, string exe, bool directCommand = false)
    {
        const string outputPrefix = "\"sDepotDownloadFileFilter\" = \"";
        bool awaitingResult = directCommand;
        foreach (string line in lines)
        {
            if (line.StartsWith(ExecCommandPrefix, StringComparison.OrdinalIgnoreCase))
                awaitingResult = MatchesFilterCommand(line, exe);
            else if (awaitingResult && line.StartsWith(outputPrefix, StringComparison.OrdinalIgnoreCase) && line.EndsWith('"'))
                return line[outputPrefix.Length..^1];
        }
        return null;
    }

    private static bool MatchesFilterCommand(string line, string exe, string? value = null)
    {
        if (!line.StartsWith(ExecCommandPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        string command = line[ExecCommandPrefix.Length..];
        string[] arguments = value is null ? [""] : value.Length == 0 ? [" \"\""] : [" " + value, " \"" + value + '"'];
        string[] executableForms = [exe, '"' + exe + '"'];
        string[] launchOptions = ["", " -silent"];
        foreach (string executable in executableForms)
        {
            foreach (string launchOption in launchOptions)
            {
                foreach (string argument in arguments)
                {
                    string full = executable + launchOption + " " + FilterCommand + argument;
                    if (command.Equals(full, StringComparison.OrdinalIgnoreCase)
                        || command.Equals('"' + full + '"', StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        return false;
    }

    internal static bool HasOpenTransfer(IEnumerable<string> lines)
    {
        var active = new HashSet<uint>();
        foreach (string line in lines)
        {
            if (StartedId(line) is uint started) active.Add(started);
            else if (CompletedId(line) is uint completed) active.Remove(completed);
            else if (line.StartsWith("Depot download failed", StringComparison.OrdinalIgnoreCase))
            {
                if (FailedId(line) is uint failed) active.Remove(failed);
                else if (active.Count == 1) active.Clear();
            }
            else if (line.StartsWith("System startup time", StringComparison.OrdinalIgnoreCase)) active.Clear();
        }
        return active.Count != 0;
    }

    internal static LogPosition Capture(string path, bool fromStart = false)
    {
        try
        {
            using var stream = Open(path);
            return new LogPosition(fromStart ? 0 : stream.Length, FileIdentity(stream));
        }
        catch (FileNotFoundException) { return new LogPosition(0, ""); }
        catch (DirectoryNotFoundException) { return new LogPosition(0, ""); }
    }

    internal static IEnumerable<string> ReadSince(string path, LogPosition position, DateTimeOffset sentAt)
    {
        var lines = new List<string>();
        Read(path, position, sentAt, lines);
        return lines;
    }

    private static void Read(string path, LogPosition position, DateTimeOffset sentAt, List<string> lines)
    {
        try
        {
            using var stream = Open(path);
            string id = FileIdentity(stream);
            if (id != position.Identity && !string.IsNullOrEmpty(position.Identity))
            {
                string archived = Path.Combine(Path.GetDirectoryName(path)!, "console_log.previous.txt");
                try
                {
                    using var previous = Open(archived);
                    if (FileIdentity(previous) == position.Identity)
                        ReadLines(previous, position.Offset, sentAt, lines);
                }
                catch (FileNotFoundException) { }
            }
            ReadLines(stream, id == position.Identity ? position.Offset : 0, sentAt, lines);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static void ReadLines(FileStream stream, long offset, DateTimeOffset sentAt, List<string> lines)
    {
        if (offset > stream.Length)
            offset = 0;
        stream.Position = offset;
        if (stream.Length - stream.Position > 8 * 1024 * 1024)
            stream.Position = stream.Length - 8 * 1024 * 1024;
        using var reader = new StreamReader(stream, Encoding.UTF8, true, 1024, leaveOpen: true);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length < 22 || line[0] != '[' || line[20] != ']' ||
                !DateTimeOffset.TryParseExact(line.AsSpan(1, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out var when) || when < sentAt.AddSeconds(-1))
                continue;
            lines.Add(line[22..].TrimEnd());
        }
    }

    internal static DepotLogResult Observe(IEnumerable<string> lines, uint depot, string manifest,
        bool exclusiveRequest = false)
    {
        bool began = false;
        bool otherDepotObserved = false;
        foreach (string line in lines)
        {
            var finished = Completed().Match(line);
            if (finished.Success && string.Equals(finished.Groups[2].Value, manifest, StringComparison.Ordinal)
                && Path.GetFileName(Path.TrimEndingDirectorySeparator(finished.Groups[1].Value)).Equals($"depot_{depot}", StringComparison.OrdinalIgnoreCase))
                return new DepotLogResult(true, finished.Groups[1].Value, null);
            if (StartedId(line) == depot)
                began = true;
            if ((StartedId(line) is uint started && started != depot)
                || (CompletedId(line) is uint completed && completed != depot))
                otherDepotObserved = true;
            if (line.StartsWith("Depot download failed", StringComparison.OrdinalIgnoreCase))
            {
                if (FailedId(line) == depot || (FailedId(line) is null && !otherDepotObserved
                    && (began || exclusiveRequest)))
                    return new DepotLogResult(began, null, line);
            }
        }
        return new DepotLogResult(began, null, null);
    }

    private static uint? StartedId(string line) => ReadId(StartedDepot().Match(line));
    private static uint? FailedId(string line) => ReadId(FailedDepot().Match(line));
    private static uint? CompletedId(string line)
    {
        var match = Completed().Match(line);
        return match.Success ? ReadId(DepotDirectory().Match(Path.GetFileName(Path.TrimEndingDirectorySeparator(match.Groups[1].Value)))) : null;
    }

    private static uint? ReadId(Match match) => match.Success && uint.TryParse(match.Groups[1].Value, NumberStyles.None,
        CultureInfo.InvariantCulture, out uint result) ? result : null;

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static string FileIdentity(FileStream stream)
    {
        if (OperatingSystem.IsWindows() && GetFileInformationByHandle(stream.SafeFileHandle, out var info))
            return $"{info.Volume:X8}{info.IndexHigh:X8}{info.IndexLow:X8}";
        return File.GetCreationTimeUtc(stream.Name).Ticks.ToString(CultureInfo.InvariantCulture);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out FileInfoData information);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoData
    {
        internal uint Attributes;
        internal uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        internal uint Volume, SizeHigh, SizeLow, LinkCount, IndexHigh, IndexLow;
    }

    [GeneratedRegex("""^Depot download complete\s*:\s*"([^"]+)"\s*\(manifest\s+([0-9]+)\)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Completed();

    [GeneratedRegex("\\bdepot\\s+([0-9]+)\\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FailedDepot();

    [GeneratedRegex("^Downloading depot ([0-9]+) \\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StartedDepot();

    [GeneratedRegex("^depot_([0-9]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DepotDirectory();
}

internal sealed record LogPosition(long Offset, string Identity);
internal sealed record DepotLogResult(bool Began, string? Output, string? Error);
