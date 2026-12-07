using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices;
using WTReplay.Core;
using WTReplay.Infrastructure;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.UI;

namespace WTReplay.Desktop;

public sealed partial class MainWindow : Window
{
    private const int MinimumWindowWidthDip = 800;
    private const int MinimumWindowHeightDip = 600;
    private MainViewModel? model;
    private XamlRoot? windowXamlRoot;
    private bool choosingClient;
    private bool confirmingStorageCleanup;
    private bool synchronizingSelection;
    private bool updatingFilters;
    private bool refreshingLegacyBuilds;
    private bool closing;
    private bool mayClose;
    private bool preparingClient;

    public MainWindow()
    {
        InitializeComponent();
        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);

        ConfigureWindowFrame();

        model = new MainViewModel(action => DispatcherQueue.TryEnqueue(() => action()));
        Root.DataContext = model;
        model.Message += ShowMessage;
        model.StateChanged += UpdateDetails;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.IsIdle))
            {
                UpdateLegacyInstallSelection();
            }
        };

        Root.Loaded += async (_, _) => await Guard(async () =>
        {
            windowXamlRoot = Root.XamlRoot;
            windowXamlRoot.Changed += WindowXamlRootChanged;
            UpdateWindowSizeConstraints();
            await model.InitializeAsync();
            RefreshLegacyBuildChoices();
            ThemePicker.SelectedIndex = model.GetTheme();
            UpdateTitleBarTheme();
            var paths = Environment.GetCommandLineArgs().Skip(1).Where(File.Exists).ToArray();
            if (paths.Length > 0) await model.ImportAsync(paths);
        });
        ReplayWorkspace.SizeChanged += (_, _) => UpdateDetailLayout();

        AppWindow.Closing += async (_, args) =>
        {
            if (mayClose || model == null) return;
            var shutdown = model.StopForExitAsync();
            if (shutdown.IsCompletedSuccessfully) return;
            args.Cancel = true;
            if (closing) return;
            closing = true;
            ShowMessage("正在保存下载任务…", false);
            try
            {
                await shutdown;
                mayClose = true;
                Close();
            }
            catch (Exception error)
            {
                closing = false;
                ShowMessage(error.GetBaseException().Message, true);
            }
        };
        Closed += (_, _) =>
        {
            AppWindow.Changed -= WindowFrameChanged;
            if (windowXamlRoot != null) windowXamlRoot.Changed -= WindowXamlRootChanged;
            model.Dispose();
        };
    }

    private void ConfigureWindowFrame()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        int width = Math.Min(display.WorkArea.Width, Math.Min(1360, Math.Max(920, display.WorkArea.Width - 120)));
        int height = Math.Min(display.WorkArea.Height, Math.Min(860, Math.Max(640, display.WorkArea.Height - 100)));
        AppWindow.Resize(new Windows.Graphics.SizeInt32(width, height));
        AppWindow.Changed += WindowFrameChanged;
        UpdateWindowSizeConstraints();
        UpdateTitleBarTheme();
    }

    private void WindowFrameChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidPresenterChange) UpdateWindowSizeConstraints();
    }

    private void WindowXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateWindowSizeConstraints();

    private void UpdateWindowSizeConstraints()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        double scale = Root.XamlRoot?.RasterizationScale
            ?? GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
        // Presenter constraints use physical pixels. Keep the logical minimum on each monitor,
        // capped by its work area so the window also fits a smaller screen at a high DPI.
        int minWidth = Math.Min(display.WorkArea.Width, (int)Math.Ceiling(MinimumWindowWidthDip * scale));
        int minHeight = Math.Min(display.WorkArea.Height, (int)Math.Ceiling(MinimumWindowHeightDip * scale));
        if (presenter.PreferredMinimumWidth != minWidth) presenter.PreferredMinimumWidth = minWidth;
        if (presenter.PreferredMinimumHeight != minHeight) presenter.PreferredMinimumHeight = minHeight;
        if (presenter.State == OverlappedPresenterState.Restored
            && (AppWindow.Size.Width < minWidth || AppWindow.Size.Height < minHeight))
            AppWindow.Resize(new Windows.Graphics.SizeInt32(Math.Max(minWidth, AppWindow.Size.Width), Math.Max(minHeight, AppWindow.Size.Height)));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    private void RootActualThemeChanged(FrameworkElement sender, object args) => UpdateTitleBarTheme();

    private void UpdateTitleBarTheme()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var titleBar = AppWindow.TitleBar;
        titleBar.ExtendsContentIntoTitleBar = true;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

        bool dark = Root.ActualTheme == ElementTheme.Dark;
        if (dark)
        {
            titleBar.ButtonForegroundColor = Color.FromArgb(255, 240, 244, 248);
            titleBar.ButtonHoverForegroundColor = Colors.White;
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(28, 255, 255, 255);
            titleBar.ButtonPressedForegroundColor = Colors.White;
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(46, 255, 255, 255);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(160, 200, 208, 218);
        }
        else
        {
            titleBar.ButtonForegroundColor = Color.FromArgb(255, 28, 32, 38);
            titleBar.ButtonHoverForegroundColor = Colors.Black;
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(18, 0, 0, 0);
            titleBar.ButtonPressedForegroundColor = Colors.Black;
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(32, 0, 0, 0);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(150, 80, 88, 96);
        }
    }

    private void ShowMessage(string message, bool error)
    {
        Notice.Message = message;
        Notice.Severity = error ? InfoBarSeverity.Error : InfoBarSeverity.Informational;
        Notice.IsOpen = true;
    }

    private async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) { ShowMessage(e.GetBaseException().Message, true); }
    }

    private void GuardSync(Action action)
    {
        try { action(); }
        catch (Exception e) { ShowMessage(e.GetBaseException().Message, true); }
    }

    private void NavigationChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (LibraryPage == null) return;
        var destination = args.IsSettingsSelected ? "settings" : (args.SelectedItem as NavigationViewItem)?.Tag as string;
        LibraryPage.Visibility = destination == "library" ? Visibility.Visible : Visibility.Collapsed;
        LegacyClientsPage.Visibility = destination == "legacy" ? Visibility.Visible : Visibility.Collapsed;
        DownloadsPage.Visibility = destination == "downloads" ? Visibility.Visible : Visibility.Collapsed;
        ClientsPage.Visibility = destination == "clients" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = destination == "settings" ? Visibility.Visible : Visibility.Collapsed;
        HelpPage.Visibility = destination == "help" ? Visibility.Visible : Visibility.Collapsed;
        if (destination == "legacy") RefreshLegacyBuildChoices();
        if (destination == "help" && model != null) model.ShowUsageGuidePrompt = false;
    }

    private void ShowUsageGuide(object sender, RoutedEventArgs e) => Navigation.SelectedItem = UsageGuideNavigation;

    private void ShowManualDownloadGuide(object sender, RoutedEventArgs e)
    {
        Navigation.SelectedItem = UsageGuideNavigation;
        ManualDownloadGuide.IsExpanded = true;
        DispatcherQueue.TryEnqueue(() => HelpPage.ChangeView(null, 0, null, disableAnimation: true));
    }

    private async void ShowUsageNotice(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var dialog = new ContentDialog
        {
            Title = "使用须知",
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.RequestedTheme,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock { Text = UsageNotice.Text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
            }
        };
        await dialog.ShowAsync();
    });

    private void GuideAddFiles(object sender, RoutedEventArgs e)
    {
        OpenLibrary(sender, e);
        AddFiles(sender, e);
    }

    private async void RefreshCurrentVersion(object sender, RoutedEventArgs e)
    {
        if (model != null) await Guard(model.RefreshCurrentVersionAsync);
        RefreshLegacyBuildChoices();
    }

    private async void ChooseCurrentClient(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var path = await PickFolder();
        if (path != null && model != null) await model.SetCurrentClientAsync(path);
        RefreshLegacyBuildChoices();
    });

    private async void ResetCurrentClient(object sender, RoutedEventArgs e)
    {
        if (model != null) await Guard(() => model.SetCurrentClientAsync(null));
        RefreshLegacyBuildChoices();
    }

    private FileOpenPicker FilePicker(string extension)
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add(extension);
        return picker;
    }

    private async Task<string?> PickFolder()
    {
        var picker = new FolderPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    private async void AddFiles(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var files = await FilePicker(".wrpl").PickMultipleFilesAsync();
        if (files.Count > 0 && model != null) await model.ImportAsync(files.Select(f => f.Path));
    });

    private async void AddFolder(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var path = await PickFolder();
        if (path != null && model != null) await model.ImportAsync([path]);
    });

    private void DragOverFiles(object sender, DragEventArgs e)
    {
        if (model?.IsIdle == true && e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "添加到录像列表";
        }
    }

    private async void DropFiles(object sender, DragEventArgs e)
    {
        if (model?.IsIdle != true || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        try
        {
            await Guard(async () =>
            {
                var items = await e.DataView.GetStorageItemsAsync();
                await model.ImportAsync(items.Select(item => item.Path));
            });
        }
        finally { deferral.Complete(); }
    }

    private void SearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) ApplyFilter();
    }

    private void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (model != null && !updatingFilters) ApplyFilter();
    }

    private void ApplyFilter() => GuardSync(() => model?.Filter(Search.Text, StateFilter.SelectedIndex, model.RecordedFrom, model.RecordedThrough));

    private void ReplayDateFilterOpening(object sender, object e)
    {
        SynchronizeFlyout(sender);
        ReplayStartDate.Date = model?.RecordedFrom is DateOnly start ? new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue)) : null;
        ReplayEndDate.Date = model?.RecordedThrough is DateOnly end ? new DateTimeOffset(end.ToDateTime(TimeOnly.MinValue)) : null;
        UpdateReplayDateValidation();
    }

    private void ReplayDateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
        => UpdateReplayDateValidation();

    private void UpdateReplayDateValidation()
    {
        if (ApplyDateFilterButton == null) return;
        bool invalid = ReplayStartDate.Date?.Date > ReplayEndDate.Date?.Date;
        ReplayDateError.Visibility = invalid ? Visibility.Visible : Visibility.Collapsed;
        ApplyDateFilterButton.IsEnabled = !invalid;
        ClearReplayStartDateButton.IsEnabled = ReplayStartDate.Date.HasValue;
        ClearReplayEndDateButton.IsEnabled = ReplayEndDate.Date.HasValue;
    }

    private void ClearReplayStartDate(object sender, RoutedEventArgs e) => ReplayStartDate.Date = null;

    private void ClearReplayEndDate(object sender, RoutedEventArgs e) => ReplayEndDate.Date = null;

    private void ApplyReplayDateFilter(object sender, RoutedEventArgs e) => GuardSync(() =>
    {
        if (model == null) return;
        DateOnly? start = ReplayStartDate.Date is DateTimeOffset from ? DateOnly.FromDateTime(from.Date) : null;
        DateOnly? end = ReplayEndDate.Date is DateTimeOffset through ? DateOnly.FromDateTime(through.Date) : null;
        model.Filter(Search.Text, StateFilter.SelectedIndex, start, end);
        ReplayDateFlyout.Hide();
    });

    private void ClearReplayDateFilter(object sender, RoutedEventArgs e) => GuardSync(() =>
    {
        model?.Filter(Search.Text, StateFilter.SelectedIndex);
        ReplayDateFlyout.Hide();
    });

    private void ReplaySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!synchronizingSelection && model is { IsRefreshingList: false } current)
            current.SetSelection(ReplayList.SelectedItem as ReplayItem);
    }

    private void ReplayListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape || ReplayList.SelectedItem is null) return;
        ReplayList.SelectedItem = null;
        e.Handled = true;
    }

    private void ReplayContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        => BindReplayContainerName(args.ItemContainer, args.InRecycleQueue ? null : args.Item as ReplayItem);

    private static void BindReplayContainerName(FrameworkElement container, ReplayItem? item)
    {
        // Bind to the item explicitly so recycled rows never retain another replay's name.
        container.ClearValue(AutomationProperties.NameProperty);
        if (item != null)
            container.SetBinding(AutomationProperties.NameProperty,
                new Binding { Source = item, Path = new PropertyPath(nameof(ReplayItem.AutomationName)) });
    }

    private void UpdateDetails()
    {
        if (model is { } current && ReplayList.SelectedItem != current.Focused)
        {
            synchronizingSelection = true;
            try { ReplayList.SelectedItem = current.Focused; }
            finally { synchronizingSelection = false; }
        }
        UpdateDetailLayout();
    }

    private void UpdateDetailLayout()
    {
        bool visible = model?.Focused != null;
        bool showBesideList = visible && ReplayWorkspace.ActualWidth >= 780;
        DetailsPane.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        DetailsColumn.Width = new GridLength(showBesideList ? 316 : 0);
        Grid.SetColumn(DetailsPane, showBesideList ? 1 : 0);
        Grid.SetRow(DetailsPane, showBesideList ? 0 : 1);
        DetailsPane.Margin = showBesideList ? new Thickness(12, 0, 0, 0) : new Thickness(0, 10, 0, 0);
        double availableHeight = ReplayWorkspace.ActualHeight;
        DetailsPane.MaxHeight = showBesideList
            ? double.PositiveInfinity
            : availableHeight > 0 ? Math.Max(92, Math.Min(164, availableHeight * 0.42)) : 140;
        DetailsWidePanel.Visibility = showBesideList ? Visibility.Visible : Visibility.Collapsed;
        DetailsCompactPanel.Visibility = showBesideList ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void ReplayDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        while (source != null && source is not ListViewItem) source = VisualTreeHelper.GetParent(source);
        if (source is ListViewItem { Content: ReplayItem replay }) await SelectClientAsync(replay);
    }

    private void ClearFilters(object sender, RoutedEventArgs e)
    {
        updatingFilters = true;
        try
        {
            Search.Text = "";
            StateFilter.SelectedIndex = 0;
            GuardSync(() => model?.Filter("", 0));
        }
        finally { updatingFilters = false; }
    }

    private async void RemoveSelected(object sender, RoutedEventArgs e)
    {
        if (model != null) await Guard(model.RemoveSelectedAsync);
    }

    private async void ImportClient(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var path = await PickFolder();
        if (path != null && model != null) await model.ImportClientAsync(path);
    });

    private async void VerifyClient(object sender, RoutedEventArgs e)
    {
        if (model != null && (sender as Button)?.Tag is string path)
            await Guard(() => model.VerifyClientAsync(path));
    }

    private void OpenReplayFolder(object sender, RoutedEventArgs e) => GuardSync(() =>
    {
        var directory = model?.Focused != null ? Path.GetDirectoryName(model.Focused.Path) : null;
        if (directory != null) model?.OpenDirectory(directory);
    });

    private void OpenStorageFolder(object sender, RoutedEventArgs e) => GuardSync(() =>
    {
        if (model != null) model.OpenDirectory(model.StorageRoot);
    });

    private void OpenDataFolder(object sender, RoutedEventArgs e) => GuardSync(() =>
    {
        if (model != null) model.OpenDirectory(model.DataLocation);
    });

    private void OpenFolderFromTag(object sender, RoutedEventArgs e) => GuardSync(() =>
    {
        if (model != null && (sender as Button)?.Tag is string path) model.OpenDirectory(path);
    });

    private void ReplayDetailsOpening(object sender, object e)
    {
        SynchronizeFlyout(sender);
        ReplayDetailsContent.Width = Math.Min(390, Math.Max(0, Root.ActualWidth - 80));
        ReplayDetailsContent.MaxHeight = Math.Max(80, Math.Min(460, Root.ActualHeight - 120));
    }

    private void SynchronizeFlyout(object sender)
    {
        if (sender is Flyout { Content: FrameworkElement content })
        {
            content.DataContext = model;
            content.RequestedTheme = Root.RequestedTheme;
            if (content.Parent is FrameworkElement presenter) presenter.RequestedTheme = Root.RequestedTheme;
        }
    }

    private async void ChooseReplayClient(object sender, RoutedEventArgs e)
    {
        if (model?.Focused is { } replay) await SelectClientAsync(replay);
    }

    private void RefreshLegacyBuildChoices()
    {
        if (model == null || LegacyBuildList == null) return;

        var previousBuild = (LegacyBuildList.SelectedItem as ClientChoice)?.Build;
        var choices = model.GetInstallChoices();

        refreshingLegacyBuilds = true;
        try
        {
            LegacyBuildList.ItemsSource = choices;
            LegacyBuildList.SelectedItem = choices.FirstOrDefault(choice => SameBuild(choice.Build, previousBuild));
        }
        finally { refreshingLegacyBuilds = false; }

        LegacyBuildEmpty.Visibility = choices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateLegacyInstallSelection();
    }

    private static bool SameBuild(BuildSpec? left, BuildSpec? right) => left is not null && right is not null
        && left.Id == right.Id && left.ProgramManifest == right.ProgramManifest && left.ResourceManifest == right.ResourceManifest;

    private void LegacyBuildSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshingLegacyBuilds) UpdateLegacyInstallSelection();
    }

    private void UpdateLegacyInstallSelection()
    {
        if (LegacyInstallDetail is null || LegacyInstallButton is null) return;
        var build = (LegacyBuildList.SelectedItem as ClientChoice)?.Build;
        LegacyInstallDetail.Text = build is null ? "先选择一个历史版本。" : ClientChoice.DescribeDownload(build);
        LegacyInstallButton.IsEnabled = model?.IsIdle == true && !preparingClient && build is not null;
    }

    private async void InstallLegacyClient(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (preparingClient || model is not { } currentModel || LegacyBuildList.SelectedItem is not ClientChoice { Build: { } build })
            return;

        var request = new PreparationRequest([build], currentModel.StorageRoot);
        preparingClient = true;
        UpdateLegacyInstallSelection();
        try
        {
            if (!currentModel.IsQueuePaused && !await EnsureStaging(request)) return;
            await currentModel.PrepareAsync(request);
            NavigateToDownloads();
        }
        finally { preparingClient = false; UpdateLegacyInstallSelection(); }
    });

    private async Task SelectClientAsync(ReplayItem replay)
    {
        if (model is not { IsIdle: true } current || choosingClient || replay.Entry.State == ReplayState.Invalid) return;
        if (replay.IsCurrentVersion)
        {
            ShowMessage("请使用最新版客户端播放这份录像。", false);
            return;
        }
        choosingClient = true;
        try
        {
            await Guard(async () =>
            {
                var dialog = new ReplayClientDialog(current, replay) { XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                var choice = dialog.SelectedChoice;
                if (choice?.Client is { } client)
                    await current.PlayAsync(replay.Entry, client);
                else if (choice?.Build is { } build)
                {
                    var request = new PreparationRequest([build], current.StorageRoot);
                    if (!current.IsQueuePaused && !await EnsureStaging(request)) return;
                    await current.PrepareAsync(request);
                    NavigateToDownloads();
                }
            });
        }
        finally { choosingClient = false; }
    }

    private async Task<bool> ConfirmStaging(SteamPreflight check)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.RequestedTheme,
            Title = "设置 Steam 下载暂存位置",
            Content = new TextBlock
            {
                Text = "Steam 下载目录\n" + check.SteamOutputPath + "\n\n当前目标\n" + check.CurrentOutputTarget + "\n\n新暂存目录\n" + check.ProposedOutputTarget + "\n\n" + check.Message,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            },
            PrimaryButtonText = "设置并继续",
            CloseButtonText = "返回",
            DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task<bool> EnsureStaging(PreparationRequest request)
    {
        if (model == null) return false;
        var check = model.CheckSteam(request with { Builds = [] });
        if (check.State == SteamPreflightState.Blocked)
        {
            ShowMessage(check.Message, true);
            return false;
        }
        if (check.SetupAction != SteamSetupAction.ConfigureStaging) return true;
        if (!await ConfirmStaging(check)) return false;
        return model.ConfigureSteam(request.StorageRoot)?.State != SteamPreflightState.Blocked;
    }

    private async void ContinueJob(object sender, RoutedEventArgs e)
    {
        if (model is not { } current || sender is not Button { Tag: string id, IsEnabled: true }) return;
        await Guard(async () =>
        {
            var request = current.CaptureQueuedJob(id);
            if (request != null && await EnsureStaging(request))
                await current.ContinueJobAsync(id);
        });
    }

    private async void PauseJob(object sender, RoutedEventArgs e)
    {
        if (model is { } current && sender is Button { Tag: string id, IsEnabled: true })
            await Guard(() => current.PauseJobAsync(id));
    }

    private async void DeleteJob(object sender, RoutedEventArgs e)
    {
        if (confirmingStorageCleanup || model is not { } current || sender is not Button { Tag: JobItem item, IsEnabled: true }) return;
        confirmingStorageCleanup = true;
        try
        {
            await Guard(async () =>
            {
                string changedNotice = "";
                while (true)
                {
                    var preview = await current.PreviewTaskDeletionAsync(item.Id);
                    var dialog = new ContentDialog
                    {
                        XamlRoot = Root.XamlRoot,
                        RequestedTheme = Root.RequestedTheme,
                        Title = "删除 " + item.Title,
                        Content = new ScrollViewer
                        {
                            MaxHeight = 360,
                            Content = new TextBlock
                            {
                                Text = changedNotice + "将清理此任务的下载文件、暂存、备份、恢复资料，以及此任务安装的托管客户端。客户端目录内的录像、截图和配置也会删除，请先备份需要保留的内容。\n\n"
                                    + string.Join("\n\n", preview.Paths)
                                    + "\n\n进行中的 Steam 传输结束后自动清理。清理失败会列出剩余内容，点击删除可重试。全部清理成功后才移除任务记录。",
                                TextWrapping = TextWrapping.Wrap,
                                IsTextSelectionEnabled = true
                            }
                        },
                        PrimaryButtonText = "删除",
                        CloseButtonText = "返回",
                        DefaultButton = ContentDialogButton.Close
                    };
                    if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                    try
                    {
                        await current.DeleteJobAsync(item.Id, preview);
                        return;
                    }
                    catch (TaskDeletionChangedException error) { changedNotice = error.Message + "\n\n"; }
                }
            });
        }
        finally { confirmingStorageCleanup = false; }
    }

    private async void UninstallClient(object sender, RoutedEventArgs e)
    {
        if (model is not { } currentModel || (sender as Button)?.Tag is not string path) return;

        await ConfirmStorageCleanup("卸载托管客户端", "卸载客户端",
            "卸载会删除下方客户端目录及其中的文件，包括保存在该目录内的录像、截图和配置。保存在其他位置的录像可改用其他客户端播放。",
            "客户端目录已移除或当前无法访问。", () => currentModel.PreviewUninstallAsync(path),
            preview => currentModel.UninstallClientAsync(path, preview));
    }

    private async Task ConfirmStorageCleanup(string title, string actionLabel, string description, string emptyMessage,
        Func<Task<StorageCleanupPreview?>> getPreview, Func<StorageCleanupPreview, Task> apply)
    {
        if (confirmingStorageCleanup) return;
        confirmingStorageCleanup = true;
        try
        {
            await Guard(async () =>
            {
                var preview = await getPreview();
                if (preview is null)
                {
                    ShowMessage(emptyMessage, false);
                    return;
                }

                const long gibibyte = 1024L * 1024 * 1024;
                string size = preview.Bytes >= gibibyte ? $"{preview.Bytes / (double)gibibyte:0.##} GiB"
                    : ReplayMapCatalog.FormatByteSize(preview.Bytes);
                var dialog = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot,
                    RequestedTheme = Root.RequestedTheme,
                    Title = title,
                    Content = new TextBlock
                    {
                        Text = $"{description}\n\n{preview.Path}\n\n合计 {preview.FileCount:N0} 个文件，大小约 {size}。实际释放空间以磁盘为准。",
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    },
                    PrimaryButtonText = actionLabel,
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await dialog.ShowAsync() == ContentDialogResult.Primary) await apply(preview);
            });
        }
        finally { confirmingStorageCleanup = false; }
    }

    private void OpenLibrary(object sender, RoutedEventArgs e) =>
        Navigation.SelectedItem = Navigation.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == "library");

    private void OpenDownloads(object sender, RoutedEventArgs e) => NavigateToDownloads();

    private void OpenLegacyClients(object sender, RoutedEventArgs e) =>
        Navigation.SelectedItem = Navigation.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == "legacy");

    private void NavigateToDownloads() =>
        Navigation.SelectedItem = Navigation.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == "downloads");

    private void OpenSettings(object sender, RoutedEventArgs e) =>
        Navigation.SelectedItem = Navigation.SettingsItem;

    private async void ChooseStorage(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var directory = await PickFolder();
        if (directory != null && model != null) await model.SetStorageAsync(directory);
    });

    private async void CheckSteam(object sender, RoutedEventArgs e)
    {
        if (model != null) await Guard(model.VerifySteamAsync);
    }

    private async void ConfigureSteam(object sender, RoutedEventArgs e)
    {
        if (model == null) return;
        await Guard(async () =>
        {
            var check = model.CheckSteam();
            if (check.State != SteamPreflightState.Blocked && check.SetupAction == SteamSetupAction.ConfigureStaging && await ConfirmStaging(check)) model.ConfigureSteam();
            else ShowMessage(check.Message, check.State == SteamPreflightState.Blocked);
        });
    }

    private async void ChooseSteam(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var file = await FilePicker(".exe").PickSingleFileAsync();
        if (file != null) model?.SetSteamPath(file.Path);
    });

    private void ThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Root == null || ThemePicker == null) return;
        Root.RequestedTheme = ThemePicker.SelectedIndex switch { 1 => ElementTheme.Light, 2 => ElementTheme.Dark, _ => ElementTheme.Default };
        UpdateTitleBarTheme();
        model?.SaveTheme(ThemePicker.SelectedIndex);
    }

    private async void ImportIndex(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var file = await FilePicker(".json").PickSingleFileAsync();
        if (file != null && model != null) await model.ImportIndexAsync(file.Path);
        RefreshLegacyBuildChoices();
    });

    private async void DiscoverHistoricalBuilds(object sender, RoutedEventArgs e)
    {
        if (model != null) await Guard(() => model.DiscoverHistoricalBuildsAsync());
        RefreshLegacyBuildChoices();
    }

    private async void VerifyHistoricalBuilds(object sender, RoutedEventArgs e)
    {
        if (model != null) await Guard(() => model.VerifyHistoricalBuildsAsync());
        RefreshLegacyBuildChoices();
    }

    private void StopHistoricalBuildVerification(object sender, RoutedEventArgs e) =>
        model?.StopHistoricalVerification();

    private async void EnableSteamBackgroundConnection(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (model == null) return;
        string path = model.GetSteamBackgroundSetupPath();
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "开启 Steam 后台连接",
            Content = new TextBlock
            {
                Text = "软件将通过 Steam 的本机调试接口提交历史下载命令，使用你在 Steam 中的登录状态。\n\n"
                    + "确认后会在以下位置创建一个空的配置文件。\n" + path
                    + "\n\n随后请从 Steam 菜单退出并重新打开 Steam，登录后再点击“检查 Steam”。",
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "创建配置文件",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) model.EnableSteamBackgroundConnection();
    });

    private async void ImportHistoricalBuilds(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var file = await FilePicker(".json").PickSingleFileAsync();
        if (file != null && model != null) await model.ImportHistoricalBuildsAsync(file.Path);
        RefreshLegacyBuildChoices();
    });

}
