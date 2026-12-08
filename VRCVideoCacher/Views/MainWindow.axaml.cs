using Avalonia.Controls;
using Avalonia.Threading;
using VRCVideoCacher.Utils;
using VRCVideoCacher.ViewModels;

namespace VRCVideoCacher.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Opened += OnWindowOpened;
        Dispatcher.UIThread.UnhandledException += OnUnhandledException;
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (e.Exception is Exception ex)
        {
            LoggerUtils.LogUnhandledException(ex, "Unhandled UI thread exception");
        }
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        // Only run once
        Opened -= OnWindowOpened;

        // Delay slightly to let the main window fully render
        await Task.Delay(500);
        Program.InitializeUIBackend();

        await TryShowCookieSetup();
    }

    private async void OnWindowReopened(object? sender, EventArgs e)
    {
        Opened -= OnWindowReopened;
        await TryShowCookieSetup();
    }

    private async Task TryShowCookieSetup()
    {
        // Delay slightly to let the main window fully render
        await Task.Delay(500);

        if (!ConfigManager.Config.YtdlpUseCookies ||
            ConfigManager.Config.CookieSetupCompleted ||
            Program.IsCookiesEnabledAndValid())
            return;

        // A hidden window can't own a dialog, wait until it's shown from the tray
        if (!IsVisible)
        {
            Opened += OnWindowReopened;
            return;
        }

        await ShowCookieSetupDialog();
    }

    private async Task ShowCookieSetupDialog()
    {
        var viewModel = new CookieSetupViewModel();
        var window = new CookieSetupWindow
        {
            DataContext = viewModel
        };

        viewModel.RequestClose += () => window.Close();

        await window.ShowDialog(this);
    }
}
