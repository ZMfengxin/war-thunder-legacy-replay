using System.Globalization;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WTReplay.Infrastructure;

// Submit commands inside the running client's shared UI context. Authentication stays in Steam.
internal static class SteamClientBridge
{
    private const int Port = 8080;
    internal const string SetupFileName = ".cef-enable-remote-debugging";
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false
    }) { Timeout = TimeSpan.FromSeconds(5) };

    internal static async Task SendAsync(SteamInstallation steam, string[] arguments, CancellationToken cancellationToken = default)
    {
        string command = FormatCommand(arguments);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (!HasSteamListener(steam)) throw Unavailable();
            string list = await Http.GetStringAsync($"http://127.0.0.1:{Port}/json/list", timeout.Token)
                .ConfigureAwait(false);
            using var targets = JsonDocument.Parse(list);
            Uri address = FindSharedContext(targets.RootElement);
            using var socket = new ClientWebSocket();
            socket.Options.Proxy = null;
            await socket.ConnectAsync(address, timeout.Token).ConfigureAwait(false);
            string expression = "(() => { if (typeof globalThis.SteamClient?.Console?.ExecCommand !== 'function') "
                + "throw new Error('Steam console unavailable'); SteamClient.Console.ExecCommand("
                + JsonSerializer.Serialize(command) + "); return true; })()";
            byte[] request = JsonSerializer.SerializeToUtf8Bytes(new
            {
                id = 1,
                method = "Runtime.evaluate",
                @params = new { expression, returnByValue = true }
            });
            await socket.SendAsync(new ArraySegment<byte>(request), WebSocketMessageType.Text, true, timeout.Token)
                .ConfigureAwait(false);
            byte[] buffer = new byte[8192];
            while (true)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult received;
                do
                {
                    received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token).ConfigureAwait(false);
                    if (received.MessageType != WebSocketMessageType.Text || message.Length + received.Count > 1024 * 1024)
                        throw Unavailable();
                    message.Write(buffer, 0, received.Count);
                } while (!received.EndOfMessage);
                using var response = JsonDocument.Parse(message.ToArray());
                var reply = response.RootElement;
                if (!reply.TryGetProperty("id", out var id) || id.GetInt32() != 1) continue;
                if (reply.TryGetProperty("error", out _) || !reply.TryGetProperty("result", out var result)
                    || result.TryGetProperty("exceptionDetails", out _)
                    || !result.TryGetProperty("result", out var value)
                    || !value.TryGetProperty("value", out var accepted) || accepted.ValueKind != JsonValueKind.True)
                    throw Unavailable();
                return;
            }
        }
        catch (Exception error) when (error is SteamBackgroundUnavailableException or HttpRequestException or WebSocketException or OperationCanceledException
            or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new SteamBackgroundUnavailableException(File.Exists(steam.BackgroundSetupPath)
                ? "Steam 后台接口没有响应。等 Steam 主窗口加载完成后重试。如果仍失败，请从 Steam 菜单退出并重新打开。"
                : "请在设置中点击“开启 Steam 后台连接”，按提示退出并重新打开 Steam，再检查。");
        }
    }

    internal static string FormatCommand(string[] arguments)
    {
        if (arguments.Length is 1 or 2 && arguments[0] == SteamConsole.FilterCommand)
        {
            if (arguments.Length == 1) return "sDepotDownloadFileFilter";
            string value = arguments[1];
            if (value.Any(character => char.IsControl(character) || character == '"'))
                throw new IOException("Steam 文件筛选器包含无法提交的字符。");
            return "sDepotDownloadFileFilter \"" + value + "\"";
        }
        if (arguments.Length is 4 or 5 && arguments[0] == "+download_depot" && arguments[1] == "236390"
            && arguments[2] is "236394" or "236391"
            && arguments.Skip(3).All(value => ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture,
                out ulong id) && id != 0))
            return "download_depot " + string.Join(' ', arguments.Skip(1));
        throw new IOException("Steam 后台命令未绑定到有效的战争雷霆 Depot 和 Manifest。");
    }

    internal static Uri FindSharedContext(JsonElement targets)
    {
        if (targets.ValueKind != JsonValueKind.Array) throw Unavailable();
        foreach (var target in targets.EnumerateArray())
        {
            if (!target.TryGetProperty("title", out var title) || title.GetString() != "SharedJSContext"
                || !target.TryGetProperty("type", out var type) || type.GetString() != "page"
                || !target.TryGetProperty("webSocketDebuggerUrl", out var socket)) continue;
            if (Uri.TryCreate(socket.GetString(), UriKind.Absolute, out var address)
                && address.Scheme == "ws" && address.Host == "127.0.0.1" && address.Port == Port
                && address.UserInfo.Length == 0 && address.AbsolutePath.StartsWith("/devtools/page/", StringComparison.Ordinal))
                return address;
        }
        throw Unavailable();
    }

    private static SteamBackgroundUnavailableException Unavailable() => new("Steam 后台接口没有响应。");

    private static bool HasSteamListener(SteamInstallation steam)
    {
        if (!OperatingSystem.IsWindows()) return false;
        int size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0);
        if (size < sizeof(int)) return false;
        IntPtr table = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(table, ref size, false, 2, 3, 0) != 0) return false;
            int rows = Marshal.ReadInt32(table);
            int rowSize = Marshal.SizeOf<TcpRow>();
            if (rows < 0 || rows > (size - sizeof(int)) / rowSize) return false;
            for (int index = 0; index < rows; index++)
            {
                var row = Marshal.PtrToStructure<TcpRow>(IntPtr.Add(table, sizeof(int) + index * rowSize));
                int port = (int)(((row.LocalPort & 0xff) << 8) | ((row.LocalPort >> 8) & 0xff));
                if (port != Port || row.LocalAddress != 0x0100007f) continue;
                string? image = SteamInstallation.GetProcessImagePath((int)row.ProcessId);
                if (image is not null && Path.GetFileName(image).Equals("steamwebhelper.exe", StringComparison.OrdinalIgnoreCase)
                    && image.StartsWith(Path.Combine(steam.Root, "bin") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        finally { Marshal.FreeHGlobal(table); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRow
    {
        internal uint State, LocalAddress, LocalPort, RemoteAddress, RemotePort, ProcessId;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool order, int family, int tableClass, uint reserved);
}
