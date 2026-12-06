using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Discovery;
using CdnClient = SteamKit2.CDN.Client;
using CdnServer = SteamKit2.CDN.Server;

namespace WTReplay.Infrastructure;

// One authenticated connection is shared by the entire verification batch.
internal sealed class SteamBackgroundSession : IAsyncDisposable
{
    private const uint AppId = 236390;
    private readonly SteamClient client;
    private readonly SteamUser user;
    private readonly SteamApps apps;
    private readonly SteamContent content;
    private readonly CallbackManager callbacks;
    private readonly CdnClient cdn;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationTokenSource disconnected = new();
    private readonly SemaphoreSlim loginGate = new(1);
    private TaskCompletionSource<bool> connectionAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<EResult> loggedOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<IDisposable> subscriptions = [];
    private readonly ConcurrentDictionary<uint, byte[]> depotKeys = new();
    private readonly ConcurrentDictionary<(uint, string), SteamContent.CDNAuthToken> cdnTokens = new();
    private readonly string accountPath;
    private readonly IProgress<SteamBackgroundLogin>? progress;
    private Task? callbackLoop;
    private CdnServer[] servers = [];
    private CdnServer? proxy;
    private volatile string? failure;
    private bool ready;
    private volatile bool connecting;
    private int nextServer;

    internal SteamBackgroundSession(string root, IProgress<SteamBackgroundLogin>? progress)
    {
        accountPath = DepotManifest.SafePath(root, "steam-account.dpapi");
        this.progress = progress;
        client = new SteamClient(SteamConfiguration.Create(builder => builder
            .WithServerListProvider(new MemoryServerListProvider())
            .WithProtocolTypes(ProtocolTypes.WebSocket)
            .WithConnectionTimeout(TimeSpan.FromSeconds(12))
            .WithHttpClientFactory(() => new HttpClient { Timeout = TimeSpan.FromSeconds(30) })));
        user = client.GetHandler<SteamUser>()!;
        apps = client.GetHandler<SteamApps>()!;
        content = client.GetHandler<SteamContent>()!;
        callbacks = new CallbackManager(client);
        cdn = new CdnClient(client);
        subscriptions.Add(callbacks.Subscribe<SteamClient.ConnectedCallback>(_ =>
        {
            connecting = false;
            connectionAttempt.TrySetResult(true);
        }));
        subscriptions.Add(callbacks.Subscribe<SteamUser.LoggedOnCallback>(result => loggedOn.TrySetResult(result.Result)));
        subscriptions.Add(callbacks.Subscribe<SteamClient.DisconnectedCallback>(result =>
        {
            if (lifetime.IsCancellationRequested) return;
            if (connecting)
            {
                if (!result.UserInitiated) connectionAttempt.TrySetResult(false);
            }
            else disconnected.Cancel();
        }));
        subscriptions.Add(callbacks.Subscribe<SteamUser.LoggedOffCallback>(result =>
        {
            failure = $"Steam 后台会话已退出（{result.Result}），请重新核对。";
            disconnected.Cancel();
        }));
    }

    internal async Task EnsureReadyAsync(CancellationToken token)
    {
        await loginGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (failure is not null) throw new SteamBackgroundUnavailableException(failure);
            if (ready)
            {
                if (disconnected.IsCancellationRequested)
                    throw new SteamBackgroundUnavailableException("Steam 后台连接已断开，请检查网络后重新核对。");
                return;
            }

            progress?.Report(new("正在连接 Steam 后台核对通道…"));
            callbackLoop = Task.Run(() =>
            {
                try
                {
                    while (!lifetime.IsCancellationRequested)
                        callbacks.RunWaitCallbacks(TimeSpan.FromMilliseconds(100));
                }
                catch (Exception)
                {
                    failure = "Steam 后台会话异常，已停止核对，请重试。";
                    disconnected.Cancel();
                }
            });
            await ConnectAsync(token).ConfigureAwait(false);

            SteamBackgroundAccount? account = SteamBackgroundAccount.Read(accountPath);
            bool newAccount = account is null;
            if (account is null)
            {
                if (progress is null)
                    throw new SteamBackgroundUnavailableException("需要 Steam 扫码登录，请在软件的旧版客户端页面开始核对。");
                var auth = await WaitAsync(client.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
                {
                    DeviceFriendlyName = "War Thunder Legacy Replay",
                    IsPersistentSession = true
                }), token).ConfigureAwait(false);
                void ShowChallenge() => progress.Report(new("请用 Steam 手机 App 扫码并确认登录。", auth.ChallengeURL));
                auth.ChallengeURLChanged = ShowChallenge;
                try
                {
                    ShowChallenge();
                    using var loginTimeout = CancellationTokenSource.CreateLinkedTokenSource(token, disconnected.Token);
                    loginTimeout.CancelAfter(TimeSpan.FromMinutes(3));
                    AuthPollResult result;
                    try { result = await auth.PollingWaitForResultAsync(loginTimeout.Token).WaitAsync(loginTimeout.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw new SteamBackgroundUnavailableException(disconnected.IsCancellationRequested
                            ? "Steam 登录连接已断开，请检查网络后重试。" : "Steam 扫码已超时，请再次点击核对生成二维码。");
                    }
                    account = new(result.AccountName, result.RefreshToken);
                }
                finally
                {
                    auth.ChallengeURLChanged = null;
                    progress.Report(new("正在确认 Steam 后台登录…"));
                }
            }

            user.LogOn(new SteamUser.LogOnDetails
            {
                Username = account.AccountName,
                AccessToken = account.RefreshToken,
                ShouldRememberPassword = true,
                LoginID = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue)
            });
            EResult loginResult = await WaitAsync(loggedOn.Task, token).ConfigureAwait(false);
            if (loginResult != EResult.OK)
            {
                if (loginResult is EResult.InvalidPassword or EResult.Expired or EResult.AccessDenied or EResult.Revoked)
                {
                    if (File.Exists(accountPath)) File.Delete(accountPath);
                    throw new SteamBackgroundUnavailableException($"Steam 登录授权已失效（{loginResult}），再次点击核对即可重新扫码。");
                }
                throw new SteamBackgroundUnavailableException($"Steam 后台登录未成功（{loginResult}），请稍后重试。");
            }
            if (newAccount) account.Save(accountPath);

            // An account-wide entitlement error ends the batch before any build is rejected.
            foreach (uint depot in new uint[] { 236394, 236391 })
            {
                var key = await WaitAsync(apps.GetDepotDecryptionKey(depot, AppId).ToTask(), token).ConfigureAwait(false);
                if (key.Result != EResult.OK)
                    throw new SteamBackgroundUnavailableException($"此 Steam 账号无法读取战争雷霆 Depot {depot}（{key.Result}）。请确认账号游戏库中已有战争雷霆后重试。");
                depotKeys[depot] = key.DepotKey;
            }
            var available = await WaitAsync(content.GetServersForSteamPipe(), token).ConfigureAwait(false);
            proxy = available.FirstOrDefault(server => server.UseAsProxy);
            servers = available.Where(server => !server.UseAsProxy && !string.IsNullOrWhiteSpace(server.Host)
                    && (server.Type is "SteamCache" or "CDN")
                    && (server.AllowedAppIds.Length == 0 || server.AllowedAppIds.Contains(AppId)))
                .OrderBy(server => server.WeightedLoad).ToArray();
            if (servers.Length == 0)
                throw new SteamBackgroundUnavailableException("Steam 未返回可用的内容服务器，请稍后重试。");
            ready = true;
            progress?.Report(new("Steam 后台已登录，正在自动核对全部候选版本。"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (SteamBackgroundUnavailableException error) { failure = error.Message; throw; }
        catch (Exception error) when (error is AuthenticationException or SteamKitWebRequestException
            or HttpRequestException or AsyncJobFailedException or TimeoutException or OperationCanceledException)
        {
            failure = error is AuthenticationException authError
                ? $"Steam 登录验证未通过（{authError.Result}），请稍后重新扫码。"
                : "无法连接 Steam 后台服务，已停止本批核对，请检查网络后重试。";
            throw new SteamBackgroundUnavailableException(failure);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            failure = "Steam 后台登录资料无法读取或保存，请检查软件 data 目录的访问权限后重试。";
            throw new SteamBackgroundUnavailableException(failure);
        }
        finally { loginGate.Release(); }
    }

    private async Task ConnectAsync(CancellationToken token)
    {
        connecting = true;
        try
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                token.ThrowIfCancellationRequested();
                connectionAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
                progress?.Report(new($"正在连接 Steam 后台服务（{attempt}/3）…"));
                client.Connect();
                try
                {
                    if (await WaitAsync(connectionAttempt.Task, token).ConfigureAwait(false)) return;
                }
                catch (TimeoutException) { client.Disconnect(); }
            }
            throw new SteamBackgroundUnavailableException("尝试三个 Steam 连接节点后仍未连通，请检查网络后重试。");
        }
        finally { connecting = false; }
    }

    internal async Task<SteamKit2.DepotManifest> DownloadManifestAsync(uint depot, ulong manifest, CancellationToken token)
    {
        await EnsureReadyAsync(token).ConfigureAwait(false);
        ulong code = await WaitAsync(content.GetManifestRequestCode(depot, AppId, manifest), token).ConfigureAwait(false);
        if (code == 0)
            throw new SteamBuildRejectedException($"Steam 未提供 Depot {depot} / Manifest {manifest} 的历史访问许可。");
        return await DownloadFromCdnAsync(depot,
            (server, auth) => cdn.DownloadManifestAsync(depot, manifest, code, server, depotKeys[depot], proxy, auth), token)
            .ConfigureAwait(false);
    }

    internal async Task<byte[]> DownloadChunkAsync(uint depot, SteamKit2.DepotManifest.ChunkData chunk, CancellationToken token)
    {
        await EnsureReadyAsync(token).ConfigureAwait(false);
        if (chunk.UncompressedLength > 16 * 1024 * 1024 || chunk.CompressedLength > 16 * 1024 * 1024)
            throw new InvalidDataException("Steam 版号资料包含过大的分块。");
        return await DownloadFromCdnAsync(depot, async (server, auth) =>
        {
            // Each attempt owns its buffer, including requests interrupted by cancellation.
            byte[] bytes = new byte[chunk.UncompressedLength];
            int written = await cdn.DownloadDepotChunkAsync(depot, chunk, server, bytes, depotKeys[depot], proxy, auth)
                .ConfigureAwait(false);
            if (written != bytes.Length) throw new InvalidDataException("Steam 版号资料分块长度不匹配。");
            return bytes;
        }, token).ConfigureAwait(false);
    }

    private async Task<T> DownloadFromCdnAsync<T>(uint depot, Func<CdnServer, string?, Task<T>> download, CancellationToken token)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (disconnected.IsCancellationRequested)
                throw new SteamBackgroundUnavailableException("Steam 后台连接已断开，请重新核对。");
            CdnServer server = servers[(uint)Interlocked.Increment(ref nextServer) % (uint)servers.Length];
            string host = server.Host!;
            cdnTokens.TryGetValue((depot, host), out var auth);
            string? authToken = auth is not null && auth.Expiration > DateTime.UtcNow ? auth.Token : null;
            try
            {
                try { return await WaitAsync(download(server, authToken), token).ConfigureAwait(false); }
                catch (SteamKitWebRequestException error) when (error.StatusCode == HttpStatusCode.Forbidden && authToken is null)
                {
                    var authorized = await WaitAsync(content.GetCDNAuthToken(AppId, depot, host), token).ConfigureAwait(false);
                    if (authorized.Result != EResult.OK)
                        throw new SteamBackgroundUnavailableException($"Steam 内容服务器授权失败（{authorized.Result}），请稍后重试。");
                    cdnTokens[(depot, host)] = authorized;
                    return await WaitAsync(download(server, authorized.Token), token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (SteamBackgroundUnavailableException) { throw; }
            catch (SteamKitWebRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new SteamBackgroundUnavailableException("Steam 内容服务器拒绝当前会话授权，请稍后重新核对。");
            }
            catch (SteamKitWebRequestException error) when (error.StatusCode == HttpStatusCode.NotFound && attempt == 2)
            {
                throw new SteamBuildRejectedException($"Steam 内容服务器未找到 Depot {depot} 的历史资料。");
            }
            catch (Exception error) when (error is SteamKitWebRequestException or HttpRequestException
                or TimeoutException or OperationCanceledException or IOException)
            {
                if (attempt == 2)
                    throw new SteamBackgroundUnavailableException("Steam 内容服务器连续连接失败，已停止核对，请检查网络后重试。");
            }
        }
        throw new SteamBackgroundUnavailableException("Steam 内容服务器不可用，请重试。");
    }

    private async Task WaitAsync(Task task, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, disconnected.Token, lifetime.Token);
        try { await task.WaitAsync(TimeSpan.FromSeconds(30), wait.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new SteamBackgroundUnavailableException(failure ?? "Steam 后台连接已断开，请检查网络后重试。");
        }
    }

    private async Task<T> WaitAsync<T>(Task<T> task, CancellationToken token)
    {
        await WaitAsync((Task)task, token).ConfigureAwait(false);
        return await task.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        cdn.Dispose();
        client.Disconnect();
        if (callbackLoop is not null) await callbackLoop.ConfigureAwait(false);
        foreach (var subscription in subscriptions) subscription.Dispose();
        loginGate.Dispose();
        // The connection may still deliver its final disconnection callback after Disconnect().
        disconnected.Dispose();
        lifetime.Dispose();
    }
}

internal sealed record SteamBackgroundAccount(string AccountName, string RefreshToken)
{
    internal static SteamBackgroundAccount? Read(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path)) return null;
        try
        {
            if (new FileInfo(path).Length > 64 * 1024) return null;
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try
            {
                var account = JsonSerializer.Deserialize<SteamBackgroundAccount>(plain);
                return string.IsNullOrWhiteSpace(account?.AccountName) || string.IsNullOrWhiteSpace(account.RefreshToken)
                    ? null : account;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
    }

    internal void Save(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Steam 授权保存需要 Windows。");
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(this);
        string temporary = path + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
