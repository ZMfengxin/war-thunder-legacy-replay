using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using WTReplay.Core;
using WTReplay.Infrastructure;

namespace WTReplay.Desktop;

public sealed class ReplayItem : ObservableObject
{
    private string? currentVersion;
    public ReplayEntry Entry { get; private set; }
    public bool IsCurrentVersion => Entry.State != ReplayState.Invalid && currentVersion != null && Entry.Version == currentVersion;
    public bool IsOlderVersion => Entry.State != ReplayState.Invalid && System.Version.TryParse(Entry.Version, out var recorded)
        && System.Version.TryParse(currentVersion, out var current) && recorded < current;
    public string Status => Entry.State == ReplayState.Invalid ? "文件异常" : Entry.Version == null ? "版号未知"
        : IsCurrentVersion ? "新录像" : IsOlderVersion ? "旧录像" : "已识别";
    public string Id => Entry.Id;
    public string Name => Entry.Name;
    public string Path => Entry.Path;
    public string Version => Entry.Version ?? "待识别";
    public string MapName => ReplayMapCatalog.FormatMapName(Entry.Map);
    public string PlayedAt => Entry.Date?.ToString("yyyy-MM-dd HH:mm") ?? "时间未知";
    public string RecordingInfo => $"录制版本 {Version}  ·  {PlayedAt}";
    public string Subtitle => MapName + "  ·  " + PlayedAt;
    public string FileSizeText => ReplayMapCatalog.FormatByteSize(Entry.FileSize);
    public string ProtocolHex => Entry.Protocol > 0 ? $"0x{Entry.Protocol:X}" : "未知";
    public string AutomationName => $"{Name}，地图 {MapName}，录制版本 {Version}，录制时间 {PlayedAt}，{Status}";
    public Visibility ValidVisibility => Entry.State != ReplayState.Invalid && !IsCurrentVersion ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CurrentVisibility => IsCurrentVersion ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InvalidVisibility => Entry.State == ReplayState.Invalid ? Visibility.Visible : Visibility.Collapsed;

    public ReplayItem(ReplayEntry entry) { Entry = entry; }

    public void SetCurrentVersion(string? version)
    {
        if (currentVersion == version) return;
        currentVersion = version;
        RaiseVersionProperties();
    }

    private void RaiseVersionProperties()
    {
        foreach (var property in new[] { nameof(IsCurrentVersion), nameof(IsOlderVersion), nameof(Status), nameof(AutomationName), nameof(ValidVisibility), nameof(CurrentVisibility) })
            OnPropertyChanged(property);
    }

    public void UpdateEntry(ReplayEntry entry)
    {
        if (Entry == entry) return;
        Entry = entry;
        foreach (var property in new[] { nameof(Entry), nameof(Name), nameof(Path), nameof(Version), nameof(RecordingInfo), nameof(MapName), nameof(PlayedAt), nameof(Subtitle), nameof(FileSizeText), nameof(ProtocolHex), nameof(AutomationName), nameof(Status), nameof(ValidVisibility), nameof(InvalidVisibility) })
            OnPropertyChanged(property);
        RaiseVersionProperties();
    }
}

public sealed record ClientItem(InstalledClient Client, DateOnly? RecordedOn, ClientVerificationResult? Verification = null)
{
    public bool IsCurrentVersion { get; init; }
    public string VersionRole { get; init; } = "版本待核对";
    public string UsageNote => IsCurrentVersion ? "可用最新版客户端播放的录像，请使用你的最新版客户端播放。" : "可在录像列表中选择此客户端播放旧录像。";
    public bool CanUninstall { get; init; }
    public string DisplayName => Client.DisplayName;
    public string Path => Client.Path;
    public string VersionText => Client.Version ?? "版本待识别";
    public string HealthText => Client.HasCoreResources ? "基础文件已找到" : "需修复资源";
    public string DateText => ClientChoice.FormatDate(RecordedOn);
    public string StatusNote => !Client.HasCoreResources
        ? "基础检查未通过：" + (Client.MissingCoreResource ?? "缺少必要的基础游戏文件")
        : $"位于 {Client.Path}";
    public string VerificationText => Verification == null
        ? "本次尚未执行逐文件校验，基础检查不代表全部地图和资源完整。"
        : "本次校验结果：" + Verification.Message;
    public Visibility IsHealthyVisibility => Client.HasCoreResources ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NeedsRepairVisibility => !Client.HasCoreResources ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UninstallVisibility => CanUninstall ? Visibility.Visible : Visibility.Collapsed;
    public string UninstallAutomationName => $"卸载 {DisplayName}";
}

public sealed class JobItem(DownloadJob job) : ObservableObject
{
    private bool steamResponded;

    public DownloadJob Job { get; private set; } = job;
    public void Update(DownloadJob value)
    {
        if (Job == value) return;
        Job = value;
        OnPropertyChanged(string.Empty);
    }
    public string Id => Job.Id;
    public string Title => $"War Thunder {Job.Build.GameVersion}";
    public string BuildSubtitle => $"Build {Job.Build.Id}";
    public string Message => Job.Stage == DownloadStage.WaitingForSteam && !Job.HasPendingSteamTransfer
        && !Job.DeletionRequested && !Job.CancellationRequested && !Job.PauseRequested
        && Job.Message == DownloadService.SteamLoginRequiredMessage
        ? steamResponded ? "Steam 后台已响应。点击“继续”恢复此任务。" : "上次准备时未确认 Steam 登录。检查上方 Steam 状态后可继续。"
        : Job.Message;

    internal void UpdateSteamCheck(bool responded)
    {
        if (steamResponded == responded) return;
        steamResponded = responded;
        OnPropertyChanged(nameof(Message));
    }

    public string Location => Job.Directory ?? System.IO.Path.Combine(Job.StorageRoot, $"steam-{Job.Build.Id}-{Job.Build.Profile}");
    public string Activity => string.IsNullOrEmpty(Job.Activity) ? Stage : Job.Activity;
    public double Progress => (Job.Progress ?? 0) * 100;
    public string ProgressText => Job.Progress.HasValue
        ? Job.Stage == DownloadStage.Downloading ? $"已完成批次 {Job.Progress.Value:P0}" : $"本阶段 {Job.Progress.Value:P0}"
        : Job.Stage == DownloadStage.Downloading ? "Steam 未提供实时百分比" : "";
    public string RecoveryHint => Job.DeletionRequested
        ? Job.Stage == DownloadStage.DeleteFailed ? "清理尚未完成，处理下方剩余内容后点击“删除”重试。" : "正在完成传输收尾和文件清理，完成后移除任务记录。"
        : Job.Stage == DownloadStage.Failed && (Job.Message.Contains("No connection", StringComparison.OrdinalIgnoreCase)
            || Job.Message.Contains("Content unavailable", StringComparison.OrdinalIgnoreCase)
            || Job.Message.Contains("No target sources connected", StringComparison.OrdinalIgnoreCase))
        ? "检查网络后，从 Steam 菜单选择“退出”，等待托盘图标消失，再打开 Steam 并点击“继续”。应用会核验并复用已有文件。"
        : Job.Stage switch
        {
            DownloadStage.Failed => "根据上方原因处理后点击继续，已下载文件会先核验再复用。",
            DownloadStage.Paused => "点击“继续”从已保存的文件恢复。",
            DownloadStage.Ready => "返回录像列表选择此版本。启动旧客户端前请先断网。",
            DownloadStage.Downloading => "Steam 负责传输，当前传输结束后自动校验。",
            DownloadStage.Verifying => "正在读取本机文件并校验，较大的文件可能需要更多时间。",
            _ => ""
        };
    public Visibility RecoveryVisibility => RecoveryHint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string RemainingPaths => string.Join("\n", Job.DeletionRemainingPaths);
    public Visibility RemainingPathsVisibility => Job.DeletionRemainingPaths.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => $"{Title}，{BuildSubtitle}，{Activity}，{ProgressText}";
    public bool IsIndeterminate => !Job.Progress.HasValue && Job.Stage is DownloadStage.Downloading or DownloadStage.Verifying or DownloadStage.Installing or DownloadStage.Preflight or DownloadStage.Deleting;
    internal bool IsPending => Job.Stage is DownloadStage.Queued or DownloadStage.Preflight or DownloadStage.WaitingForSteam
        or DownloadStage.Downloading or DownloadStage.Verifying or DownloadStage.Installing or DownloadStage.Paused
        || Job.DeletionRequested || (Job.CancellationRequested && Job.HasPendingSteamTransfer);
    public bool CanRetry => !Job.DeletionRequested && (Job.PauseRequested || Job.Stage is DownloadStage.Failed
        or DownloadStage.WaitingForSteam or DownloadStage.Paused or DownloadStage.Cancelled or DownloadStage.Queued or DownloadStage.Uninstalled);
    public bool CanPause => !Job.DeletionRequested && !Job.PauseRequested && Job.Stage is DownloadStage.Queued or DownloadStage.Preflight
        or DownloadStage.WaitingForSteam or DownloadStage.Downloading or DownloadStage.Verifying or DownloadStage.Installing;
    public bool CanDelete => Job.Stage != DownloadStage.Deleting;
    internal bool CanManageRecord => !Job.DeletionRequested && !Job.CancellationRequested && !Job.HasPendingSteamTransfer
        && Job.Stage is DownloadStage.Ready or DownloadStage.Failed or DownloadStage.Cancelled or DownloadStage.Uninstalled;
    public Visibility ContinueVisibility => CanRetry ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PauseVisibility => CanPause ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProgressVisibility => Job.Stage is DownloadStage.Cancelled or DownloadStage.Uninstalled or DownloadStage.Failed
        or DownloadStage.Ready or DownloadStage.Paused or DownloadStage.DeleteFailed ? Visibility.Collapsed : Visibility.Visible;
    public Visibility IsReadyVisibility => Job.Stage == DownloadStage.Ready ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IsFailedVisibility => Job.Stage is DownloadStage.Failed or DownloadStage.DeleteFailed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IsPausedVisibility => Job.PauseRequested || Job.Stage is DownloadStage.Paused or DownloadStage.WaitingForSteam or DownloadStage.Deleting
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IsActiveVisibility => !Job.DeletionRequested && !Job.PauseRequested && Job.Stage is DownloadStage.Queued or DownloadStage.Preflight
        or DownloadStage.Downloading or DownloadStage.Verifying or DownloadStage.Installing ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IsInactiveVisibility => Job.Stage is DownloadStage.Cancelled or DownloadStage.Uninstalled ? Visibility.Visible : Visibility.Collapsed;
    public string Stage => Job.Stage == DownloadStage.DeleteFailed ? "删除未完成" : Job.DeletionRequested ? "正在删除"
        : Job.PauseRequested && Job.Stage is DownloadStage.Queued or DownloadStage.Preflight or DownloadStage.WaitingForSteam
            or DownloadStage.Downloading or DownloadStage.Verifying or DownloadStage.Installing ? "正在暂停" : Job.Stage switch
    {
        DownloadStage.Queued => "等待准备",
        DownloadStage.Preflight => "检查空间与客户端",
        DownloadStage.WaitingForSteam => "等待 Steam",
        DownloadStage.Downloading => "Steam 正在下载",
        DownloadStage.Verifying => "校验文件",
        DownloadStage.Installing => "组装客户端",
        DownloadStage.Ready => "已准备就绪",
        DownloadStage.Paused => "已暂停",
        DownloadStage.Failed => "需要处理",
        DownloadStage.Cancelled => "已停止",
        DownloadStage.Uninstalled => "未安装",
        _ => Job.Stage.ToString()
    };
}

public sealed record ClientChoice(string Version, DateOnly? RecordedOn, string Detail, InstalledClient? Client = null, BuildSpec? Build = null)
{
    public string Label => $"{Version}  ·  {FormatDate(RecordedOn)}";
    public static string FormatDate(DateOnly? date) => date is DateOnly value ? $"记录日期 {value:yyyy-MM-dd}" : "记录日期未知";
    internal static string DescribeDownload(BuildSpec build)
    {
        var details = new List<string> { $"Build {build.Id}" };
        if (build.EstimatedDiskGiB is double disk) details.Add($"安装后约占 {disk:0.##} GiB");
        if (build.EstimatedDownloadGiB is double network) details.Add($"不复用本机文件时预计下载 {network:0.##} GiB");
        return string.Join(" · ", details);
    }
    public override string ToString() => Label + "，" + Detail;
}

public sealed record PreparationRequest(IReadOnlyList<BuildSpec> Builds, string StorageRoot);

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly string dataRoot;
    private readonly string projectRoot;
    private readonly string historicalCatalogPath;
    private readonly Action<Action> dispatch;
    private ReplayService? service;
    private LibraryRepository? repository;
    private DownloadService? downloader;
    private readonly List<ReplayItem> all = [];
    private IReadOnlyList<InstalledClient> installations = [];
    private InstalledClient? currentClient;
    private bool showUsageGuidePrompt;
    private ReplayItem? focusedReplay;
    private readonly Dictionary<string, ClientVerificationResult> clientVerifications = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim clientRefresh = new(1, 1);
    private string search = "";
    private int filter;
    private bool busy;
    private Process? game;
    private bool disposed;
    private bool initialized;
    private string storageRoot;
    private string librarySummary = "正在载入wrpl录像文件…";
    private SteamPreflight steamPreflight = new()
    {
        State = SteamPreflightState.NeedsSetup,
        Message = "正在读取 Steam 设置…"
    };
    private bool steamCheckInProgress;
    private string indexSummary = "正在读取版本索引…";
    private string historyCatalogSummary = "正在读取 Steam 历史版本目录…";
    private string? historyScanWarning;
    private string historicalOperationStatus = string.Empty;
    private bool historicalOperationInProgress;
    private double historicalOperationProgress;
    private int historicalOperationCompleted;
    private int historicalOperationTotal;
    private CancellationTokenSource? historicalVerificationCancellation;
    private TaskCompletionSource? historicalVerificationFinished;

    public event Action<string, bool>? Message;
    public event Action? StateChanged;
    public ObservableCollection<ReplayItem> VisibleReplays { get; } = [];
    public ObservableCollection<ClientItem> Clients { get; } = [];
    public ObservableCollection<JobItem> Jobs { get; } = [];
    public ObservableCollection<JobItem> VisibleJobs { get; } = [];

    public bool IsIdle => !busy;
    public bool IsRefreshingList { get; private set; }
    public Visibility BusyVisibility => busy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => all.Count == 0 && !busy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FilterEmptyVisibility => all.Count > 0 && VisibleReplays.Count == 0 && !busy ? Visibility.Visible : Visibility.Collapsed;
    public DateOnly? RecordedFrom { get; private set; }
    public DateOnly? RecordedThrough { get; private set; }
    public bool HasDateFilter => RecordedFrom.HasValue || RecordedThrough.HasValue;
    public string DateFilterLabel => HasDateFilter ? "日期已筛选" : "录制日期";
    public Visibility DateFilterVisibility => HasDateFilter ? Visibility.Visible : Visibility.Collapsed;
    public string DateFilterSummary => !HasDateFilter ? "" : RecordedFrom == RecordedThrough
        ? $"录制日期 {RecordedFrom:yyyy-MM-dd}（全天）"
        : $"录制日期 {RecordedFrom?.ToString("yyyy-MM-dd") ?? "不限开始"} 至 {RecordedThrough?.ToString("yyyy-MM-dd") ?? "不限结束"}（包含所选当天）";
    public Visibility HasActiveFilterVisibility => !string.IsNullOrEmpty(search) || filter != 0 || HasDateFilter ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HasNoJobsVisibility => VisibleJobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string EmptyJobsTitle => "暂无下载或准备任务";
    public string EmptyJobsHint => "在“旧版客户端”页选择并下载版本，或在“wrpl录像文件”页按录像选择客户端。";
    public Visibility HasNoClientsVisibility => Clients.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public int TotalCount => all.Count;
    public int VisibleCount => VisibleReplays.Count;

    public string StorageRoot { get => storageRoot; private set => SetProperty(ref storageRoot, value); }
    public string DataLocation => dataRoot;
    public string IndexSummary { get => indexSummary; private set => SetProperty(ref indexSummary, value); }
    public string HistoryCatalogSummary { get => historyCatalogSummary; private set => SetProperty(ref historyCatalogSummary, value); }
    public string HistoricalOperationStatus => historicalOperationStatus;
    public Visibility HistoricalOperationStatusVisibility => string.IsNullOrWhiteSpace(historicalOperationStatus)
        ? Visibility.Collapsed : Visibility.Visible;
    public Visibility HistoricalOperationProgressVisibility => historicalOperationInProgress
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HistoricalVerificationStopVisibility => historicalVerificationCancellation is null
        ? Visibility.Collapsed : Visibility.Visible;
    public bool HistoricalVerificationStopEnabled => historicalVerificationCancellation is { IsCancellationRequested: false };
    public double HistoricalOperationProgress => historicalOperationProgress;
    public bool HistoricalOperationIsIndeterminate => historicalOperationInProgress && historicalOperationTotal == 0;
    public string HistoricalOperationProgressText => historicalOperationTotal == 0
        ? string.Empty
        : $"已处理 {historicalOperationCompleted}/{historicalOperationTotal} 个 Build（{historicalOperationProgress:P0}）";
    public string? CurrentClientVersion => currentClient?.Version;
    public bool HasCustomCurrentClient => repository?.GetSetting("currentClientPath") != null;
    public string CurrentVersionSummary => CurrentClientVersion is string version
        ? $"当前版本 {version} · {(HasCustomCurrentClient ? "手动指定" : "Steam 日常安装")} · 同版号录像标为新录像"
        : "尚未识别当前版本，请指定已更新到最新版的日常游戏客户端。";
    public string CurrentClientPath => currentClient?.Path ?? repository?.GetSetting("currentClientPath") ?? "自动检测 Steam 日常安装";
    public bool ShowUsageGuidePrompt
    {
        get => showUsageGuidePrompt;
        set
        {
            if (SetProperty(ref showUsageGuidePrompt, value) && !value)
                repository?.SetSetting("usageGuideDismissed", "1");
        }
    }
    public string LibrarySummary { get => librarySummary; private set => SetProperty(ref librarySummary, value); }
    public Visibility PendingVisibility => Jobs.Any(j => j.IsPending)
        ? Visibility.Visible : Visibility.Collapsed;

    public bool CanCheckSteam => downloader is not null && !busy && !steamCheckInProgress;
    public string SteamStatus => steamCheckInProgress ? "正在检查本机 Steam，请稍候…" : steamPreflight.Message;
    public string SteamPath => repository?.GetSetting("steamExePath") ?? "自动检测本机 Steam 安装位置";
    public string SteamBadgeText => steamCheckInProgress ? "检查中" : steamPreflight.SetupAction switch
    {
        SteamSetupAction.LocateSteam => "找不到 Steam",
        SteamSetupAction.StartSteam => "Steam 未运行",
        SteamSetupAction.SignIn => "待登录",
        SteamSetupAction.ConfigureStaging => "检查暂存",
        SteamSetupAction.EnableBridge => "待开启后台连接",
        SteamSetupAction.VerifyBridge => "后台待复查",
        SteamSetupAction.SteamBusy => "Steam 正忙",
        SteamSetupAction.RestartSteam => "需重启 Steam",
        _ when steamPreflight.BridgeResponded => "后台已响应",
        _ when steamPreflight.State == SteamPreflightState.Ready => "桌面已登录",
        _ when steamPreflight.State == SteamPreflightState.Blocked => "需处理",
        _ => "待配置"
    };
    public Visibility SteamReadyVisibility => !steamCheckInProgress && steamPreflight.State == SteamPreflightState.Ready ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SteamSetupVisibility => steamCheckInProgress || steamPreflight.State == SteamPreflightState.NeedsSetup ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SteamBlockedVisibility => !steamCheckInProgress && steamPreflight.State == SteamPreflightState.Blocked ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SteamEnableBridgeVisibility => !steamCheckInProgress && steamPreflight.SetupAction == SteamSetupAction.EnableBridge
        ? Visibility.Visible : Visibility.Collapsed;

    public bool IsQueuePaused => repository?.GetSetting("downloadQueuePaused") == "1";
    public string QueueStatusText => Jobs.Any(j => j.Job.Stage == DownloadStage.Deleting) ? "正在清理任务"
        : Jobs.Any(j => j.Job.Stage is DownloadStage.Downloading or DownloadStage.Verifying or DownloadStage.Installing or DownloadStage.Preflight) ? "队列运行中"
        : Jobs.Any(j => j.Job.Stage == DownloadStage.WaitingForSteam) ? "等待 Steam"
        : Jobs.Any(j => j.Job.Stage == DownloadStage.Queued) ? "任务已排队"
        : Jobs.Any(j => j.Job.Stage == DownloadStage.Paused || j.Job.PauseRequested) ? "任务等待继续"
        : Jobs.Any(j => j.Job.Stage == DownloadStage.DeleteFailed) ? "删除需要处理"
        : "队列空闲";
    public string QueueHint => "准备与复用 → 下载 → 校验 → 安装。暂停会等待当前文件或 Steam 传输结束。删除会清理任务专属文件。";

    public ReplayItem? Focused => focusedReplay;
    public bool CanChooseForReplay => IsIdle && Focused is { IsCurrentVersion: false } item && item.Entry.State != ReplayState.Invalid;
    public bool CanRemoveReplay => IsIdle && Focused is not null;
    public bool CanTryReplay => IsIdle && game == null;

    public string DetailName => Focused?.Name ?? "";
    public string DetailVersion => Focused?.Version ?? "";
    public string DetailDate => Focused?.PlayedAt ?? "";
    public string DetailMapDisplay => Focused?.MapName ?? "";
    public string DetailMapRaw => Focused == null ? "" : ReplayMapCatalog.FormatMissionSummary(Focused.Entry.Map, Focused.Entry.Mission);
    public string DetailFileInfo => Focused == null ? "" : $"{Focused.FileSizeText} · 协议 {Focused.ProtocolHex}";
    public string DetailPath => Focused?.Path ?? "";
    public string DetailStatusText => Focused?.Status ?? "";
    public string DetailMatchHint => Focused?.Entry.State == ReplayState.Invalid ? Focused.Entry.Error ?? "无法读取录像文件。"
        : Focused?.IsCurrentVersion == true ? $"此录像与当前客户端 {CurrentClientVersion} 版号相同，可用最新版客户端播放。请使用你的最新版客户端播放。"
        : Focused?.Entry.Version is null ? "录像格式中没有可识别的录制版号，无法自动定位历史客户端。请手动选择已安装客户端播放。"
        : GetHistoricalReplayHint(Focused.Entry.Version);

    public MainViewModel(Action<Action> dispatch)
    {
        this.dispatch = dispatch;
        dataRoot = App.DataDirectory;
        historicalCatalogPath = System.IO.Path.Combine(dataRoot, "historical-builds.json");
        projectRoot = FindProjectRoot();
        storageRoot = System.IO.Path.Combine(projectRoot, "managed-clients");
    }

    public async Task InitializeAsync()
    {
        if (initialized) return;
        initialized = true;
        SetBusy(true);
        try
        {
            Directory.CreateDirectory(dataRoot);
            string indexPath = GetActiveVersionIndexPath();
            service = new ReplayService(indexPath, historicalCatalogPath);
            UpdateIndexSummary();
            repository = await Task.Run(() => new LibraryRepository(System.IO.Path.Combine(dataRoot, "library.db")));
            showUsageGuidePrompt = repository.GetSetting("usageGuideDismissed") != "1";
            OnPropertyChanged(nameof(ShowUsageGuidePrompt));
            StorageRoot = repository.GetSetting("storageRoot") ?? storageRoot;
            OnPropertyChanged(nameof(SteamPath));
            await Task.Run(() => repository.ImportLegacyClients(System.IO.Path.Combine(projectRoot, "dist", "WTReplay", "data", "clients.xml"), service));
            all.AddRange((await Task.Run(() => repository.GetReplays().Select(ReplayService.Refresh).ToArray())).Select(entry => new ReplayItem(entry)));
            downloader = new DownloadService(repository);
            downloader.JobChanged += JobUpdated;
            await downloader.ReconcileLocalAsync();
            RefreshSteamSummary();
            RefreshJobs();
            await RefreshClientsAsync();
            UpdateLibraryView();

            var maintainedHistory = HistoricalBuildCatalog.Load(
                System.IO.Path.Combine(AppContext.BaseDirectory, "historical-builds.json"));
            IReadOnlyList<HistoricalBuildCandidate> merged;
            try
            {
                SetHistoricalOperationProgress(0, 0);
                SetHistoricalOperationStatus("正在扫描 Steam 更新日志…", true);
                var discovery = await Task.Run(() =>
                    downloader.DiscoverHistoricalBuildsDetailed(historicalCatalogPath, maintainedHistory));
                if (disposed) return;
                merged = discovery.Candidates;
                historyScanWarning = discovery.Warnings.Count == 0
                    ? null : "日志部分未读取：" + string.Join("；", discovery.Warnings);
                SetHistoricalOperationStatus(FormatHistoryScanResult(discovery), false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or ArgumentException or InvalidOperationException)
            {
                if (disposed) return;
                historyScanWarning = "Steam 日志暂时无法读取：" + error.Message;
                SetHistoricalOperationStatus("扫描失败：" + error.Message, false);
                merged = await Task.Run(() => HistoricalBuildCatalog.MergeAndSave(historicalCatalogPath, maintainedHistory));
            }
            if (disposed) return;
            if (!service.HistoricalBuilds.SequenceEqual(merged))
                service = new ReplayService(indexPath, historicalCatalogPath);
            UpdateIndexSummary();
            RaiseDetails();
        }
        catch (Exception e) { Notify("载入失败。" + e.Message, true); }
        finally { SetBusy(false); }
    }

    public async Task ImportAsync(IEnumerable<string> paths)
    {
        if (busy || service == null || repository == null) return;
        SetBusy(true);
        try
        {
            var result = await service.ImportWithDetailsAsync(paths);
            var entries = result.Entries;
            await Task.Run(() => repository.UpsertReplays(entries));
            var existing = all.ToDictionary(e => e.Id);
            int added = 0;
            foreach (var entry in entries)
            {
                if (existing.TryGetValue(entry.Id, out var item)) item.UpdateEntry(entry);
                else { all.Add(new ReplayItem(entry)); added++; }
            }
            RefreshFilter();
            UpdateLibraryView();
            RefreshHistoricalCoverage();
            var summary = entries.Count == 0
                ? "未发现新的 .wrpl 录像文件。"
                : $"已读取 {entries.Count} 份录像（新增 {added} 份）。";
            if (result.DuplicatePathCount > 0) summary += $"跳过 {result.DuplicatePathCount} 项重复路径。";
            if (result.Issues.Count > 0) summary += $"{result.Issues.Count} 项读取失败：{result.Issues[0].Message}";
            Notify(summary, result.Issues.Count > 0);
        }
        finally { SetBusy(false); }
    }

    private async Task RefreshClientsAsync()
    {
        if (service == null || repository == null) return;
        await clientRefresh.WaitAsync();
        try
        {
            var paths = repository.GetClients().Select(c => c.Path).ToList();
            var dailyPaths = downloader == null ? [] : await Task.Run(downloader.DiscoverInstalledGamePaths);
            paths.AddRange(dailyPaths);
            string? specifiedPath = repository.GetSetting("currentClientPath");
            if (specifiedPath != null) paths.Add(specifiedPath);
            var found = await service.DiscoverClientsInRootsAsync([System.IO.Path.Combine(projectRoot, "clients"), StorageRoot], paths);
            var unusable = repository.GetJobsWithUnusableClients();
            installations = found.Select(client =>
            {
                var damaged = unusable.FirstOrDefault(job => string.Equals(job.Directory, client.Path, StringComparison.OrdinalIgnoreCase));
                return damaged == null ? client : client with { HasCoreResources = false, MissingCoreResource = damaged.Message };
            }).ToList();
            var currentCandidates = installations.Where(client => specifiedPath != null
                ? string.Equals(client.Path, specifiedPath, StringComparison.OrdinalIgnoreCase)
                : dailyPaths.Contains(client.Path, StringComparer.OrdinalIgnoreCase));
            currentClient = currentCandidates.Where(client => Version.TryParse(client.Version, out var version) && version.Revision >= 0)
                .OrderByDescending(client => Version.Parse(client.Version!)).FirstOrDefault();
            await Task.Run(() => { foreach (var item in installations) repository.UpsertClient(item); });
        }
        finally { clientRefresh.Release(); }
    }

    public async Task RefreshCurrentVersionAsync()
    {
        if (busy) return;
        SetBusy(true);
        try
        {
            await RefreshClientsAsync();
            UpdateLibraryView();
            Notify(CurrentVersionSummary);
        }
        finally { SetBusy(false); }
    }

    public async Task SetCurrentClientAsync(string? path)
    {
        if (busy || service == null || repository == null) return;
        SetBusy(true);
        try
        {
            InstalledClient? client = path == null ? null : await Task.Run(() => service.InspectClient(path));
            if (client != null)
            {
                if (!Version.TryParse(client.Version, out var version) || version.Revision < 0)
                    throw new InvalidDataException("无法识别此客户端版号，请选择已更新到最新版的日常游戏目录。");
                repository.UpsertClient(client);
            }
            repository.SetSetting("currentClientPath", client?.Path);
            await RefreshClientsAsync();
            UpdateLibraryView();
            Notify(CurrentVersionSummary);
        }
        finally { SetBusy(false); }
    }

    public bool IsCurrentVersion(string? version) => CurrentClientVersion != null && version == CurrentClientVersion;

    public async Task ImportClientAsync(string path)
    {
        if (service == null || repository == null) return;
        SetBusy(true);
        try
        {
            var client = await Task.Run(() => service.InspectClient(path));
            await Task.Run(() => repository.UpsertClient(client));
            await RefreshClientsAsync();
            UpdateLibraryView();
            Notify("客户端已加入资料库。");
        }
        finally { SetBusy(false); }
    }

    public void SetSelection(ReplayItem? item)
    {
        if (item is not null && !VisibleReplays.Contains(item)) item = null;
        if (focusedReplay == item) return;
        focusedReplay = item;
        RaiseDetails();
    }

    public void Filter(string query, int state, DateOnly? recordedFrom = null, DateOnly? recordedThrough = null)
    {
        if (recordedFrom > recordedThrough)
            throw new ArgumentException("结束日期不能早于开始日期，请重新选择。");
        search = query.Trim();
        filter = state;
        RecordedFrom = recordedFrom;
        RecordedThrough = recordedThrough;
        RefreshFilter();
        RaiseDetails();
    }

    private void RefreshFilter()
    {
        var visible = new List<ReplayItem>();
        foreach (var item in all.OrderByDescending(r => r.Entry.Date).ThenBy(r => r.Name))
        {
            if (!string.IsNullOrEmpty(search))
            {
                var haystack = string.Join(' ', item.Name, item.MapName, item.Entry.Map, item.Entry.Mission, item.Version);
                if (!haystack.Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
            }
            if (filter == 1 && (item.Entry.State == ReplayState.Invalid || item.Entry.Version == null)
                || filter == 2 && item.Status != "版号未知" || filter == 3 && item.Status != "文件异常"
                || filter == 4 && !item.IsCurrentVersion || filter == 5 && !item.IsOlderVersion) continue;
            if (HasDateFilter)
            {
                if (item.Entry.Date is not DateTime recordedAt) continue;
                var recordedOn = DateOnly.FromDateTime(recordedAt);
                if (recordedOn < RecordedFrom || recordedOn > RecordedThrough) continue;
            }
            visible.Add(item);
        }
        IsRefreshingList = true;
        try
        {
            var visibleIds = visible.Select(r => r.Id).ToHashSet();
            for (int index = VisibleReplays.Count - 1; index >= 0; index--)
                if (!visibleIds.Contains(VisibleReplays[index].Id)) VisibleReplays.RemoveAt(index);
            for (int index = 0; index < visible.Count; index++)
            {
                int oldIndex = VisibleReplays.IndexOf(visible[index]);
                if (oldIndex < 0) VisibleReplays.Insert(index, visible[index]);
                else if (oldIndex != index) VisibleReplays.Move(oldIndex, index);
            }
        }
        finally { IsRefreshingList = false; }
        if (focusedReplay is not null && !VisibleReplays.Contains(focusedReplay)) focusedReplay = null;
        UpdateLibrarySummary();
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(FilterEmptyVisibility));
        OnPropertyChanged(nameof(HasActiveFilterVisibility));
        OnPropertyChanged(nameof(DateFilterLabel));
        OnPropertyChanged(nameof(DateFilterVisibility));
        OnPropertyChanged(nameof(DateFilterSummary));
        OnPropertyChanged(nameof(VisibleCount));
        OnPropertyChanged(nameof(TotalCount));
    }

    private void UpdateLibrarySummary()
    {
        LibrarySummary = all.Count == 0 ? "添加 .wrpl 文件以查看录制版本和时间" : $"共 {all.Count} 份录像";
        if (all.Count > 0 && CurrentClientVersion != null)
            LibrarySummary += $" · 新录像 {all.Count(item => item.IsCurrentVersion)} 份 · 旧录像 {all.Count(item => item.IsOlderVersion)} 份";
        if (VisibleReplays.Count != all.Count) LibrarySummary += $" · 当前显示 {VisibleReplays.Count} 份";
    }

    private void UpdateLibraryView()
    {
        var managedPaths = Jobs.Where(item => item.CanManageRecord && item.Job.Directory != null
            && item.Job.Stage is (DownloadStage.Ready or DownloadStage.Failed))
            .Select(item => item.Job.Directory!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Clients.Clear();
        foreach (var client in installations)
            Clients.Add(new ClientItem(client, service?.GetClientRecordedOn(client), clientVerifications.GetValueOrDefault(client.Path))
            {
                IsCurrentVersion = IsCurrentVersion(client.Version),
                VersionRole = IsCurrentVersion(client.Version) ? "当前版客户端"
                    : Version.TryParse(client.Version, out var version) && Version.TryParse(CurrentClientVersion, out var current)
                        ? version < current ? "旧版客户端" : "其他版本客户端" : "版本待核对",
                CanUninstall = !IsCurrentVersion(client.Version) && managedPaths.Contains(client.Path)
            });
        foreach (var item in all) item.SetCurrentVersion(CurrentClientVersion);
        foreach (var property in new[] { nameof(CurrentClientVersion), nameof(CurrentVersionSummary), nameof(CurrentClientPath), nameof(HasCustomCurrentClient) })
            OnPropertyChanged(property);
        RefreshFilter();
        RefreshHistoricalCoverage();
        OnPropertyChanged(nameof(HasNoClientsVisibility));
        RaiseDetails();
    }

    public IReadOnlyList<ClientChoice> GetInstalledChoices() => Clients
        .Where(item => item.Client.HasCoreResources && !IsCurrentVersion(item.Client.Version))
        .OrderByDescending(item => item.RecordedOn).ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
        .Select(item => new ClientChoice(item.VersionText, item.RecordedOn, item.Path, Client: item.Client)).ToArray();

    public IReadOnlyList<ClientChoice> GetInstallChoices()
    {
        if (service == null) return [];

        Version? currentVersion = Version.TryParse(CurrentClientVersion, out var parsedCurrent) ? parsedCurrent : null;
        return service.GetAvailableBuilds()
            .Where(build => !IsCurrentVersion(build.GameVersion)
                && (currentVersion == null || Version.TryParse(build.GameVersion, out var buildVersion)
                    && buildVersion < currentVersion))
            .Select(build => new ClientChoice(build.GameVersion, build.SteamRecordedOn, $"Build {build.Id}", Build: build))
            .ToArray();
    }

    public string DescribeHistoryCoverage(ReplayItem item)
    {
        if (service == null || item.Entry.State == ReplayState.Invalid) return "";
        if (item.Entry.Version is not string version)
            return "无法从文件头识别这份录像的录制版号，请手动选择已安装客户端播放。";
        return service.GetBuildsForVersion(version).Any() ? "" : GetHistoricalReplayHint(version);
    }

    public IReadOnlyList<HistoricalBuildCandidate> GetHistoricalBuilds() => service?.HistoricalBuilds ?? [];

    public int ReplayCount => all.Count;

    public int UnidentifiedReplayCount => all.Count(item => item.Entry.State != ReplayState.Invalid
        && item.Entry.Version is null);

    public async Task RemoveSelectedAsync()
    {
        if (repository is not { } savedRepository || !IsIdle || Focused is not { } item) return;
        SetBusy(true);
        try
        {
            await Task.Run(() => savedRepository.RemoveReplay(item.Id));
            all.Remove(item);
            UpdateLibraryView();
            Notify($"已将「{item.Name}」移出列表，原录像文件已保留。");
        }
        finally { SetBusy(false); }
    }

    public async Task PlayAsync(ReplayEntry replay, InstalledClient client)
    {
        if (service == null || !CanTryReplay) return;
        SetBusy(true);
        try
        {
            await RefreshClientsAsync();
            UpdateLibraryView();
            if (IsCurrentVersion(replay.Version) || IsCurrentVersion(client.Version))
                throw new InvalidOperationException("可用最新版客户端播放的录像，请使用你的最新版客户端播放。");
            if (!installations.Any(item => item.Id == client.Id && item.HasCoreResources))
                throw new InvalidOperationException("客户端已移除或需要修复，请重新选择。");
            var start = await Task.Run(() => service.CreateManualStartInfo(replay, client));
            var process = Process.Start(start) ?? throw new IOException("Windows 未返回游戏进程。");
            game = process;
            process.Exited += (_, _) => dispatch(() =>
            {
                if (disposed || game != process) return;
                var exit = process.ExitCode;
                game = null;
                process.Dispose();
                OnPropertyChanged(nameof(CanTryReplay));
                Notify(exit == 0 ? "游戏客户端已退出。" : "游戏客户端已退出，退出码 " + exit + "。", exit != 0);
            });
            process.EnableRaisingEvents = true;
            Notify("已启动 " + client.Version + " 客户端。");
        }
        finally { SetBusy(false); }
    }

    public PreparationRequest? CaptureQueuedJob(string? id = null)
    {
        var job = id != null ? Jobs.FirstOrDefault(j => j.Id == id && j.CanRetry)?.Job
            : Jobs.Where(j => j.IsPending).OrderByDescending(j => j.Job.HasPendingSteamTransfer)
                .ThenBy(j => j.Job.CreatedAt).FirstOrDefault()?.Job;
        return job == null ? null : new([job.Build], string.IsNullOrEmpty(job.StorageRoot) ? StorageRoot : job.StorageRoot);
    }

    private void RefreshSteamSummary()
    {
        if (downloader == null || steamCheckInProgress) return;
        var check = downloader.CheckSteam(StorageRoot);
        if (check.State == SteamPreflightState.Ready && check.SteamExePath == steamPreflight.SteamExePath
            && steamPreflight.SetupAction is SteamSetupAction.EnableBridge or SteamSetupAction.VerifyBridge)
            return;
        steamPreflight = check;
        RaiseSteamStatus();
    }

    private void RaiseSteamStatus()
    {
        OnPropertyChanged(nameof(CanCheckSteam));
        OnPropertyChanged(nameof(SteamStatus));
        OnPropertyChanged(nameof(SteamBadgeText));
        OnPropertyChanged(nameof(SteamReadyVisibility));
        OnPropertyChanged(nameof(SteamSetupVisibility));
        OnPropertyChanged(nameof(SteamBlockedVisibility));
        OnPropertyChanged(nameof(SteamEnableBridgeVisibility));
        foreach (var job in Jobs) RefreshJobSteamMessage(job);
    }

    private void RefreshJobSteamMessage(JobItem job) => job.UpdateSteamCheck(!steamCheckInProgress && steamPreflight.BridgeResponded
        && string.Equals(Path.TrimEndingDirectorySeparator(job.Job.StorageRoot), Path.TrimEndingDirectorySeparator(StorageRoot), StringComparison.OrdinalIgnoreCase));

    public SteamPreflight CheckSteam(PreparationRequest? request = null)
    {
        if (downloader == null) throw new InvalidOperationException("下载服务尚未载入。");
        var result = downloader.CheckSteam(request?.StorageRoot ?? StorageRoot, request?.Builds.FirstOrDefault());
        if (request is null && !steamCheckInProgress)
        {
            steamPreflight = result;
            RaiseSteamStatus();
        }
        return result;
    }

    public async Task VerifySteamAsync()
    {
        if (downloader == null || !CanCheckSteam) return;
        steamCheckInProgress = true;
        RaiseSteamStatus();
        try { steamPreflight = await downloader.VerifyBridgeAsync(StorageRoot); }
        finally
        {
            steamCheckInProgress = false;
            RaiseSteamStatus();
        }
    }

    public string GetSteamBackgroundSetupPath() =>
        (downloader ?? throw new InvalidOperationException("下载服务尚未载入。")).GetSteamBackgroundSetupPath();

    public void EnableSteamBackgroundConnection()
    {
        if (downloader == null || !CanCheckSteam) return;
        string result = downloader.EnableSteamBackgroundConnection();
        if (steamPreflight.SetupAction == SteamSetupAction.EnableBridge)
        {
            steamPreflight = steamPreflight with { SetupAction = SteamSetupAction.VerifyBridge, Message = result };
            RaiseSteamStatus();
        }
        SetHistoricalOperationStatus(result, false);
        Notify(result);
    }

    public SteamPreflight? ConfigureSteam(string? root = null)
    {
        if (downloader == null) return null;
        var result = downloader.ConfigureStaging(root ?? StorageRoot);
        RefreshSteamSummary();
        Notify(result.Message, result.State == SteamPreflightState.Blocked);
        return result;
    }

    public async Task PrepareAsync(PreparationRequest request)
    {
        if (downloader == null) return;
        await RefreshClientsAsync();
        UpdateLibraryView();
        if (request.Builds.Any(build => IsCurrentVersion(build.GameVersion)))
            throw new InvalidOperationException("当前版本请通过日常游戏客户端使用，可选择其他历史版本。");
        await downloader.PrepareAsync(request.Builds, request.StorageRoot);
        RefreshJobs();
        UpdateLibraryView();
    }

    public async Task PauseJobAsync(string id)
    {
        if (downloader == null) return;
        await downloader.PauseAsync(id);
        RefreshJobs();
    }

    public async Task ContinueJobAsync(string id)
    {
        if (downloader == null) return;
        await downloader.ContinueAsync(id);
        RefreshJobs();
    }

    public Task<TaskDeletionPreview> PreviewTaskDeletionAsync(string id) =>
        (downloader ?? throw new InvalidOperationException("下载服务尚未载入。")).PreviewTaskDeletionAsync(id);

    public async Task DeleteJobAsync(string id, TaskDeletionPreview preview)
    {
        if (downloader == null) return;
        await downloader.DeleteAsync(id, preview);
        RefreshJobs();
    }

    public Task<StorageCleanupPreview?> PreviewUninstallAsync(string path) =>
        downloader?.PreviewUninstallAsync(path) ?? Task.FromResult<StorageCleanupPreview?>(null);

    public async Task UninstallClientAsync(string path, StorageCleanupPreview preview)
    {
        if (downloader == null) return;
        if (busy) throw new InvalidOperationException("请等待当前操作完成后再卸载客户端。");
        SetBusy(true);
        try
        {
            await clientRefresh.WaitAsync();
            try { await downloader.UninstallAsync(path, preview); }
            finally
            {
                clientRefresh.Release();
                clientVerifications.Remove(path);
                RefreshJobs();
                await RefreshClientsAsync();
                UpdateLibraryView();
            }
            Notify("托管客户端已卸载。");
        }
        finally { SetBusy(false); }
    }

    private void JobUpdated(DownloadJob job)
    {
        dispatch(async () =>
        {
            if (disposed) return;
            try
            {
                string? removedClientPath = job.Stage is DownloadStage.Uninstalled or DownloadStage.Deleted
                    ? Jobs.FirstOrDefault(item => item.Id == job.Id)?.Job.Directory : null;
                RefreshJobs();
                if (job.Stage is DownloadStage.Failed or DownloadStage.WaitingForSteam or DownloadStage.Ready)
                    RefreshSteamSummary();
                if (job.Stage is DownloadStage.Ready or DownloadStage.Uninstalled or DownloadStage.Deleted)
                {
                    if (removedClientPath != null) clientVerifications.Remove(removedClientPath);
                    await RefreshClientsAsync();
                    UpdateLibraryView();
                    if (job.Stage == DownloadStage.Ready) Notify(job.Build.GameVersion + " 已准备就绪。");
                    if (job.Stage == DownloadStage.Deleted) Notify(job.Build.GameVersion + " 已删除，任务专属文件和恢复资料已清理。");
                }

            }
            catch (Exception e) { Notify(e.Message, true); }
        });
    }

    private void RefreshJobs()
    {
        if (repository == null) return;
        var saved = repository.GetJobs().OrderByDescending(j => j.CreatedAt).ToArray();
        var ids = saved.Select(job => job.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var removed in Jobs.Where(item => !ids.Contains(item.Id)).ToArray()) Jobs.Remove(removed);
        foreach (var job in saved)
        {
            var existing = Jobs.FirstOrDefault(item => item.Id == job.Id);
            if (existing == null)
            {
                existing = new JobItem(job);
                Jobs.Add(existing);
            }
            else existing.Update(job);
            RefreshJobSteamMessage(existing);
        }
        RefreshJobVisibility();
        OnPropertyChanged(nameof(IsQueuePaused));
        OnPropertyChanged(nameof(QueueStatusText));
        OnPropertyChanged(nameof(QueueHint));
        OnPropertyChanged(nameof(PendingVisibility));
    }

    private void RefreshJobVisibility()
    {
        var visible = Jobs.OrderByDescending(item => item.Job.CreatedAt).ToArray();
        foreach (var removed in VisibleJobs.Except(visible).ToArray()) VisibleJobs.Remove(removed);
        for (int index = 0; index < visible.Length; index++)
        {
            int current = VisibleJobs.IndexOf(visible[index]);
            if (current < 0) VisibleJobs.Insert(index, visible[index]);
            else if (current != index) VisibleJobs.Move(current, index);
        }
        OnPropertyChanged(nameof(HasNoJobsVisibility));
        OnPropertyChanged(nameof(EmptyJobsTitle));
        OnPropertyChanged(nameof(EmptyJobsHint));
    }

    public async Task SetStorageAsync(string directory)
    {
        if (repository == null) return;
        if (Jobs.Any(j => j.Job.Stage is DownloadStage.Preflight or DownloadStage.Downloading or DownloadStage.Verifying or DownloadStage.Installing))
            throw new InvalidOperationException("请在当前准备步骤结束后更换资料库位置。");
        StorageRoot = directory;
        repository.SetSetting("storageRoot", directory);
        RefreshSteamSummary();
        await RefreshClientsAsync();
        UpdateLibraryView();
        Notify("已保存客户端资料库位置。");
    }

    public int GetTheme() => int.TryParse(repository?.GetSetting("theme"), out var value) && value is >= 0 and <= 2 ? value : 0;
    public void SaveTheme(int value) => repository?.SetSetting("theme", value.ToString());

    public void SetSteamPath(string path)
    {
        if (downloader == null) return;
        downloader.SetSteamPath(path);
        OnPropertyChanged(nameof(SteamPath));
        CheckSteam();
    }

    public async Task VerifyClientAsync(string path)
    {
        if (busy || downloader == null) return;
        var client = installations.FirstOrDefault(c => c.Path == path);
        if (client == null) return;
        SetBusy(true);
        try
        {
            var progress = new Progress<double>(value => Notify("正在校验 " + client.DisplayName + " · " + value.ToString("P0")));
            var builds = client.Version is string version ? service?.GetBuildsForVersion(version) : null;
            var result = await downloader.VerifyClientAsync(client, progress, indexedBuilds: builds);
            clientVerifications[client.Path] = result;
            RefreshJobs();
            await RefreshClientsAsync();
            UpdateLibraryView();
            Notify(result.Message, !result.Success);
        }
        finally { SetBusy(false); }
    }

    public async Task ImportIndexAsync(string path)
    {
        if (busy) return;
        SetBusy(true);
        try
        {
            var candidate = await Task.Run(() => new ReplayService(path,
                System.IO.Path.Combine(dataRoot, "historical-builds.json")));
            var target = System.IO.Path.Combine(dataRoot, "versions.json");
            var temporary = target + ".tmp";
            if (!System.IO.Path.GetFullPath(path).Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(path, temporary, true);
                if (File.Exists(target)) File.Copy(target, target + ".bak", true);
                File.Move(temporary, target, true);
            }
            service = candidate;
            UpdateIndexSummary();
            UpdateLibraryView();
            Notify("版本索引已更新。");
        }
        finally { SetBusy(false); }
    }

    public async Task DiscoverHistoricalBuildsAsync()
    {
        if (busy || repository == null || service == null || downloader == null) return;
        SetBusy(true);
        SetHistoricalOperationProgress(0, 0);
        SetHistoricalOperationStatus("正在读取 Steam 更新日志…", true);
        try
        {
            var maintained = HistoricalBuildCatalog.Load(
                System.IO.Path.Combine(AppContext.BaseDirectory, "historical-builds.json"));
            var discovery = await Task.Run(() =>
                downloader.DiscoverHistoricalBuildsDetailed(historicalCatalogPath, maintained));
            historyScanWarning = discovery.Warnings.Count == 0
                ? null : "日志部分未读取：" + string.Join("；", discovery.Warnings);
            service = new ReplayService(GetActiveVersionIndexPath(), historicalCatalogPath);
            UpdateIndexSummary();
            RefreshHistoricalCoverage();
            string result = FormatHistoryScanResult(discovery);
            SetHistoricalOperationStatus(result, false);
            Notify(result + " " + HistoryCatalogSummary, discovery.Warnings.Count > 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or ArgumentException)
        {
            historyScanWarning = "Steam 日志暂时无法读取：" + error.Message;
            RefreshHistoricalCoverage();
            SetHistoricalOperationStatus("扫描失败：" + error.Message, false);
            Notify("Steam 更新日志扫描失败，历史版本目录和录像库均已保留。" + error.Message, true);
        }
        finally { SetBusy(false); }
    }

    public async Task ImportHistoricalBuildsAsync(string path)
    {
        if (busy || service == null) return;
        SetBusy(true);
        try
        {
            var imported = await Task.Run(() => HistoricalBuildCatalog.Load(path));
            var candidates = imported.Select(candidate => candidate with
            {
                GameVersion = null,
                Status = HistoricalBuildResolutionStatus.Discovered,
                Detail = "目录导入后需由本机 Steam 核验 warthunder.yup。"
            }).ToArray();
            var merged = await Task.Run(() => HistoricalBuildCatalog.MergeAndSave(historicalCatalogPath, candidates));
            service = new ReplayService(GetActiveVersionIndexPath(), historicalCatalogPath);
            UpdateIndexSummary();
            RefreshHistoricalCoverage();
            Notify($"已导入并检查 {imported.Count} 条历史构建记录。版号仍需本机 Steam 核验。目录现有 {merged.Count} 条。{HistoryCatalogSummary}", false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or InvalidDataException or InvalidOperationException or ArgumentException
            or System.Text.Json.JsonException)
        {
            Notify("历史构建目录无效，原目录和录像库均已保留。" + error.Message, true);
        }
        finally { SetBusy(false); }
    }

    public async Task VerifyHistoricalBuildsAsync()
    {
        if (busy || service == null || downloader == null) return;
        var missing = all.Where(item => Version.TryParse(item.Entry.Version, out _)
                && !service.GetBuildsForVersion(item.Entry.Version!).Any())
            .GroupBy(item => item.Entry.Version!, StringComparer.Ordinal)
            .Select(group => group.OrderBy(item => item.Entry.Date).First().Entry)
            .ToArray();
        var pending = HistoricalBuildCatalog.SelectVerificationCandidates(service.HistoricalBuilds,
            candidate => MissingReplayDistance(candidate, missing));
        if (pending.Count == 0)
        {
            string result = missing.Length == 0 ? "所有可识别录像版号均有已核实的客户端构建。"
                : "历史目录中没有可继续核对的 Steam Build。" + HistoryCatalogSummary;
            SetHistoricalOperationStatus(result, false);
            Notify(result, missing.Length > 0);
            return;
        }

        SetBusy(true);
        SetHistoricalOperationProgress(0, pending.Count);
        SetHistoricalOperationStatus($"开始核对 {pending.Count} 个待核实 Build…", true);
        var cancellation = new CancellationTokenSource();
        historicalVerificationCancellation = cancellation;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        historicalVerificationFinished = finished;
        bool acceptingProgress = true;
        OnPropertyChanged(nameof(HistoricalVerificationStopVisibility));
        OnPropertyChanged(nameof(HistoricalVerificationStopEnabled));
        try
        {
            string sourceRoot = System.IO.Path.Combine(dataRoot, "historical-metadata");
            var progress = new Progress<HistoricalBuildVerificationProgress>(update =>
            {
                if (!acceptingProgress || cancellation.IsCancellationRequested) return;
                SetHistoricalOperationProgress(update.Completed, update.Total);
                SetHistoricalOperationStatus(update.Message, true);
            });
            var loginProgress = new Progress<SteamBackgroundLogin>(update =>
            {
                if (!acceptingProgress || cancellation.IsCancellationRequested) return;
                SetHistoricalOperationStatus(update.Message, true);
            });
            var updated = await downloader.VerifyHistoricalBuildsAsync(historicalCatalogPath, sourceRoot, pending,
                cancellation.Token, progress, loginProgress);
            acceptingProgress = false;
            service = new ReplayService(GetActiveVersionIndexPath(), historicalCatalogPath);
            UpdateIndexSummary();

            int verified = updated.Count(candidate => candidate.Status == HistoricalBuildResolutionStatus.Verified);
            int rejected = updated.Count(candidate => candidate.Status == HistoricalBuildResolutionStatus.SteamRejected);
            int unavailable = updated.Count(candidate => candidate.Status == HistoricalBuildResolutionStatus.NoVersionMetadata);
            int retryable = updated.Count(candidate => candidate.Status == HistoricalBuildResolutionStatus.RetryableFailure);
            string outcome = $"{(updated.Count < pending.Count ? "本次核对已停止" : "本次核对已完成")}。已处理 {updated.Count}/{pending.Count} 个，"
                + $"版号已确认 {verified} 个，Steam 拒绝 {rejected} 个，缺少版号资料 {unavailable} 个，可重试失败 {retryable} 个。";
            if (!cancellation.IsCancellationRequested && updated.Count < pending.Count)
                outcome += updated.LastOrDefault()?.Detail;
            if (DownloadService.HasPendingHistoricalSource(sourceRoot))
                outcome += "Steam 已接收的请求会继续结束，再次核对时会先恢复暂存。";
            RefreshHistoricalCoverage();
            SetHistoricalOperationProgress(updated.Count, pending.Count);
            SetHistoricalOperationStatus(outcome, false);
            Notify(outcome + HistoryCatalogSummary, retryable > 0 || rejected > 0 || unavailable > 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or ArgumentException)
        {
            SetHistoricalOperationStatus("核对中断：已完成的版号记录已保存，可以再次核对继续。" + error.Message, false);
            Notify("历史 Build 核对中断。已完成的版号记录已保存，可以再次核对继续。" + error.Message, true);
        }
        finally
        {
            acceptingProgress = false;
            historicalVerificationCancellation = null;
            cancellation.Dispose();
            OnPropertyChanged(nameof(HistoricalVerificationStopVisibility));
            OnPropertyChanged(nameof(HistoricalVerificationStopEnabled));
            SetBusy(false);
            historicalVerificationFinished = null;
            finished.TrySetResult();
            service = new ReplayService(GetActiveVersionIndexPath(), historicalCatalogPath);
            UpdateIndexSummary();
            RefreshHistoricalCoverage();
        }
    }

    public void StopHistoricalVerification()
    {
        if (historicalVerificationCancellation is not { IsCancellationRequested: false } cancellation) return;
        cancellation.Cancel();
        OnPropertyChanged(nameof(HistoricalVerificationStopEnabled));
        SetHistoricalOperationStatus("正在停止后续核对。Steam 已接收的请求会继续结束，再次核对时会先恢复暂存。", true);
    }

    private static long MissingReplayDistance(HistoricalBuildCandidate candidate, IReadOnlyList<ReplayEntry> replays)
    {
        if (replays.Count == 0) return long.MaxValue;
        return replays.Where(replay => replay.Date.HasValue)
            .Select(replay => Math.Abs((long)candidate.RecordedOn.DayNumber - DateOnly.FromDateTime(replay.Date!.Value).DayNumber))
            .DefaultIfEmpty(long.MaxValue).Min();
    }

    public void OpenDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            throw new DirectoryNotFoundException("目录尚未创建或当前不可访问：" + path);
        Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{path}\"", UseShellExecute = true });
    }

    private void UpdateIndexSummary()
    {
        if (service == null) return;
        var stats = service.IndexStats;
        int verified = service.HistoricalBuilds.Count(candidate => candidate.Status == HistoricalBuildResolutionStatus.Verified);
        int discovered = service.HistoricalBuilds.Count(candidate => candidate.Status == HistoricalBuildResolutionStatus.Discovered);
        int rejected = service.HistoricalBuilds.Count(candidate => candidate.Status == HistoricalBuildResolutionStatus.SteamRejected);
        int incomplete = service.HistoricalBuilds.Count(candidate => candidate.Status == HistoricalBuildResolutionStatus.NoVersionMetadata);
        int retryable = service.HistoricalBuilds.Count(candidate => candidate.Status == HistoricalBuildResolutionStatus.RetryableFailure);
        IndexSummary = $"版本索引 {stats.BuildCount} 个 · Steam 目录 {verified} 个已核实，{discovered} 个待核实，{rejected} 个被拒，{incomplete} 个缺少版号，{retryable} 个待重试";
        RefreshHistoricalCoverage();
    }

    private string GetActiveVersionIndexPath()
    {
        string imported = System.IO.Path.Combine(dataRoot, "versions.json");
        return File.Exists(imported) ? imported : System.IO.Path.Combine(AppContext.BaseDirectory, "versions.json");
    }

    private void RefreshHistoricalCoverage()
    {
        if (service == null) return;
        var replayVersions = all.Where(item => Version.TryParse(item.Entry.Version, out _))
            .Select(item => item.Entry.Version!).Distinct(StringComparer.Ordinal).ToArray();
        var availableVersions = service.GetAvailableBuilds().Select(build => build.GameVersion)
            .ToHashSet(StringComparer.Ordinal);
        int covered = replayVersions.Count(availableVersions.Contains);
        var earliest = replayVersions.Select(Version.Parse).OrderBy(version => version).FirstOrDefault();
        int unknown = all.Count(item => item.Entry.State != ReplayState.Invalid && item.Entry.Version is null);
        string earliestText = earliest is null ? "没有可识别的录制版号"
            : availableVersions.Contains(earliest.ToString()) ? $"最早版号 {earliest} 已有候选"
            : $"最早版号 {earliest} 尚无已核实候选";
        HistoryCatalogSummary = $"录像版号覆盖 {covered}/{replayVersions.Length} 种 · {earliestText} · {unknown} 份录像无法识别版号"
            + (historyScanWarning is null ? "" : " · " + historyScanWarning);
    }

    private static string FormatHistoryScanResult(HistoricalBuildDiscoveryResult discovery)
    {
        string sources = discovery.ScannedFiles.Count == 0
            ? "没有可读取的 Steam 日志文件" : "已读取 " + string.Join("、", discovery.ScannedFiles);
        string result = $"扫描完成：{sources}，本次找到 {discovery.ScannedCandidateCount} 个双 Depot 候选，历史目录共 {discovery.Candidates.Count} 个 Build。";
        return discovery.Warnings.Count == 0 ? result : result + " 部分日志未读取：" + string.Join("；", discovery.Warnings);
    }

    private void SetHistoricalOperationStatus(string status, bool inProgress)
    {
        historicalOperationStatus = status;
        historicalOperationInProgress = inProgress;
        OnPropertyChanged(nameof(HistoricalOperationStatus));
        OnPropertyChanged(nameof(HistoricalOperationStatusVisibility));
        OnPropertyChanged(nameof(HistoricalOperationProgressVisibility));
    }

    private void SetHistoricalOperationProgress(int completed, int total)
    {
        historicalOperationCompleted = Math.Clamp(completed, 0, Math.Max(total, 0));
        historicalOperationTotal = Math.Max(total, 0);
        historicalOperationProgress = historicalOperationTotal == 0
            ? 0
            : (double)historicalOperationCompleted / historicalOperationTotal;
        OnPropertyChanged(nameof(HistoricalOperationProgress));
        OnPropertyChanged(nameof(HistoricalOperationProgressText));
        OnPropertyChanged(nameof(HistoricalOperationIsIndeterminate));
    }

    private string GetHistoricalReplayHint(string version)
    {
        var builds = service?.GetBuildsForVersion(version) ?? [];
        if (builds.Count > 0)
            return $"历史目录中有 {builds.Count} 个 Build 对应版号 {version}。录像兼容性仍需实际播放确认。";

        var matching = service?.HistoricalBuilds.Where(candidate => candidate.GameVersion == version).ToArray() ?? [];
        if (matching.Any(candidate => candidate.Status == HistoricalBuildResolutionStatus.SteamRejected))
            return $"版号 {version} 的候选 Steam 清单已明确拒绝，当前历史目录没有可用的精确客户端。可手动选择已安装客户端播放。";
        if (matching.Any(candidate => candidate.Status == HistoricalBuildResolutionStatus.RetryableFailure))
            return $"版号 {version} 的 Steam 历史清单暂时无法核实，恢复 Steam 会话或网络后可以重试。可手动选择已安装客户端播放。";
        if (service?.HistoricalBuilds.Any(candidate => candidate.Status == HistoricalBuildResolutionStatus.Discovered) == true)
            return $"尚未从 Steam 历史清单核实版号 {version}。录像清单中有待核对的旧版候选，请更新历史目录后重试。";
        return $"历史目录尚无版号 {version} 的已核实客户端。可手动选择已安装客户端播放，或导入更新的历史构建目录。";
    }

    private void SetBusy(bool value)
    {
        busy = value;
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(CanCheckSteam));
        OnPropertyChanged(nameof(BusyVisibility));
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(FilterEmptyVisibility));
        OnPropertyChanged(nameof(CanRemoveReplay));
        OnPropertyChanged(nameof(CanTryReplay));
        OnPropertyChanged(nameof(CanChooseForReplay));
    }

    private void RaiseDetails()
    {
        foreach (var property in new[]
        {
            nameof(DetailName), nameof(DetailVersion), nameof(DetailDate),
            nameof(DetailMapDisplay), nameof(DetailMapRaw), nameof(DetailFileInfo), nameof(DetailPath),
            nameof(DetailStatusText), nameof(DetailMatchHint),
            nameof(CanRemoveReplay), nameof(CanChooseForReplay), nameof(CanTryReplay)
        })
            OnPropertyChanged(property);
        StateChanged?.Invoke();
    }

    private void Notify(string message, bool error = false) => Message?.Invoke(message, error);

    private static string FindProjectRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
            if (File.Exists(System.IO.Path.Combine(folder.FullName, "build-modern.ps1"))
                && File.Exists(System.IO.Path.Combine(folder.FullName, "app", "WTReplay.Desktop", "WTReplay.Desktop.csproj")))
                return folder.FullName;
        return AppContext.BaseDirectory;
    }

    public void Dispose()
    {
        disposed = true;
        historicalVerificationCancellation?.Cancel();
        if (downloader != null) downloader.JobChanged -= JobUpdated;
        game?.Dispose();
    }

    public Task StopForExitAsync()
    {
        SetBusy(true);
        historicalVerificationCancellation?.Cancel();
        return Task.WhenAll(historicalVerificationFinished?.Task ?? Task.CompletedTask,
            downloader?.StopForExitAsync() ?? Task.CompletedTask);
    }
}
