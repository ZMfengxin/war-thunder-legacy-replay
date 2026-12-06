using Microsoft.UI.Xaml;

namespace WTReplay.Desktop;

public partial class App : Application
{
    internal static string DataDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "data");

    private Window? window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (window is not null)
        {
            window.Activate();
            return;
        }
        if (UsageNotice.HasAcceptedCurrentVersion())
        {
            OpenPlayer();
            return;
        }

        var notice = new UsageNoticeWindow();
        window = notice;
        notice.Accepted += () =>
        {
            if (window != notice) return;
            OpenPlayer();
            notice.Close();
        };
        notice.Closed += (_, _) =>
        {
            if (window == notice) Exit();
        };
        notice.Activate();
    }

    private void OpenPlayer()
    {
        window = new MainWindow();
        window.Activate();
    }
}
