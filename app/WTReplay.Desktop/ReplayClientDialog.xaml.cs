using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WTReplay.Core;

namespace WTReplay.Desktop;

public sealed partial class ReplayClientDialog : ContentDialog
{
    private readonly MainViewModel model;
    private readonly IReadOnlyList<ClientChoice> installed;
    private readonly IReadOnlyList<ClientChoice> installable;
    public ClientChoice? SelectedChoice => ClientPicker.SelectedItem as ClientChoice;

    public ReplayClientDialog(MainViewModel model, ReplayItem replay)
    {
        this.model = model;
        installed = model.GetInstalledChoices();
        installable = model.GetInstallChoices();
        InitializeComponent();
        DataContext = model;
        ReplayName.Text = replay.Name;
        RecordingInfo.Text = replay.RecordingInfo;
        CoverageNote.Text = model.DescribeHistoryCoverage(replay);
        CoverageNote.Visibility = CoverageNote.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        PlayMode.IsEnabled = replay.Entry.State != ReplayState.Invalid && model.CanTryReplay && installed.Count > 0;
        ModePicker.SelectedIndex = PlayMode.IsEnabled ? 0 : 1;
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        bool play = ModePicker.SelectedIndex == 0;
        var choices = play ? installed : installable;
        ClientPicker.ItemsSource = choices;
        ClientPicker.SelectedIndex = -1;
        ClientPicker.IsEnabled = choices.Count > 0;
        PrimaryButtonText = play ? "用此版本播放" : "安装此版本";
        OfflineReminder.Visibility = play ? Visibility.Visible : Visibility.Collapsed;
        OfflineConfirmed.Visibility = play ? Visibility.Visible : Visibility.Collapsed;
        OfflineConfirmed.IsChecked = false;
        UpdateSelection();
    }

    private void ClientChanged(object sender, SelectionChangedEventArgs e) => UpdateSelection();
    private void OfflineConfirmationChanged(object sender, RoutedEventArgs e) => UpdateSelection();

    private void UpdateSelection()
    {
        if (ChoiceDetail is null) return;
        var choice = SelectedChoice;
        IsPrimaryButtonEnabled = choice?.Build != null || (choice?.Client != null && model.CanTryReplay && OfflineConfirmed.IsChecked == true);
        ChoiceDetail.Text = choice?.Build is { } build ? ClientChoice.DescribeDownload(build) : choice?.Detail ?? (ModePicker.SelectedIndex == 1 && installable.Count == 0
            ? "版本索引暂无可安装构建。" : "");
        ChoiceDetail.Visibility = ChoiceDetail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

}
