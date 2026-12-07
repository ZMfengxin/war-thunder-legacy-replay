using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace WTReplay.Desktop;

public sealed partial class UsageNoticeWindow : Window
{
    private bool saving;
    private bool closed;

    internal event Action? Accepted;

    public UsageNoticeWindow()
    {
        InitializeComponent();
        NoticeText.Text = UsageNotice.Text;
        Closed += (_, _) => closed = true;

        string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
        int width = Math.Min(area.Width, (int)Math.Ceiling(600 * scale));
        int height = Math.Min(area.Height, (int)Math.Ceiling(350 * scale));
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
        }
    }

    private void AgreementChanged(object sender, RoutedEventArgs e) =>
        AcceptButton.IsEnabled = Agreement.IsChecked == true && !saving;

    private void Decline(object sender, RoutedEventArgs e) => Close();

    private async void Accept(object sender, RoutedEventArgs e)
    {
        if (saving || Agreement.IsChecked != true) return;
        saving = true;
        AcceptButton.IsEnabled = false;
        SaveError.IsOpen = false;
        try
        {
            await Task.Run(UsageNotice.AcceptCurrentVersion);
        }
        catch (Exception error) when (UsageNotice.IsStorageError(error))
        {
            if (closed) return;
            saving = false;
            SaveError.IsOpen = true;
            AcceptButton.IsEnabled = Agreement.IsChecked == true;
            return;
        }

        if (!closed) Accepted?.Invoke();
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);
}
