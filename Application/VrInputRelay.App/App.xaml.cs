using System.ComponentModel;
using System.Net;
using System.Security;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Win32;
using VrInputRelay.Core;
using VrInputRelay.Core.ViewModels;

namespace VrInputRelay.App;

/// <summary>
/// The desktop wrapper: one window, a notification-area icon, and a supervised
/// <c>vr-input-relay serve --json</c> process that owns the Bluetooth helper.
/// </summary>
public partial class App : Application
{
    private const string AppName = "VR Input Relay";
    private const string SettingsKey = @"HKEY_CURRENT_USER\Software\VrInputRelay";
    private const string MonochromeTrayIconSetting = "MonochromeTrayIcon";

    private ServiceSupervisor? supervisor;
    private MainViewModel? viewModel;
    private MainWindow? window;
    private TrayIcon? tray;
    private Task? exiting;
    private bool toldAboutTray;

    /// <summary>Creates the app.</summary>
    public App() => InitializeComponent();

    /// <inheritdoc />
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var dispatcher = new DispatcherQueueDispatcher(DispatcherQueue.GetForCurrentThread());
        supervisor = new ServiceSupervisor(new CliLauncher(() => CliLocator.Locate(AppContext.BaseDirectory)));
        viewModel = new MainViewModel(supervisor, dispatcher, PcName(), resetBluetooth: BluetoothRadio.ResetAsync);
        bool monochrome = LoadMonochromeTrayIcon();
        window = new MainWindow(viewModel, ExitAsync, monochrome, SetMonochromeTrayIcon);

        tray = new TrayIcon(AppName, monochrome);
        tray.Activated += ToggleWindow;
        tray.MenuItems = TrayMenu;
        window.HiddenToTray += () =>
        {
            if (toldAboutTray)
                return;
            toldAboutTray = true;
            tray.ShowNotification(AppName, "Still running here. Use this icon to open the window, stop forwarding, or exit.");
        };
        viewModel.PropertyChanged += OnViewModelChanged;
        viewModel.ForwardingEnded += (title, message) =>
        {
            if (!window.IsShown)
                tray.ShowNotification(title, message);
        };

        window.Activate();
        viewModel.StartPolling();
        _ = supervisor.StartAsync();
    }

    /// <summary>Stops forwarding, shuts down the CLI and helper, and exits. Safe to call more than once.</summary>
    public Task ExitAsync() => exiting ??= ExitCoreAsync();

    private async Task ExitCoreAsync()
    {
        tray?.SetTooltip($"{AppName} — shutting down");
        if (supervisor is not null)
            await supervisor.ShutdownAsync();
        viewModel?.Dispose();
        tray?.Dispose();
        if (window is not null)
        {
            window.AllowClose = true;
            window.Close();
        }
        Exit();
    }

    private TrayMenuItem[] TrayMenu()
    {
        bool shown = window?.IsShown == true;
        bool forwarding = viewModel?.IsForwarding == true;
        return
        [
            shown
                ? new TrayMenuItem("Minimize to tray", () => window?.HideToTray(), IsDefault: true)
                : new TrayMenuItem($"Open {AppName}", () => window?.ShowFromTray(), IsDefault: true),
            TrayMenuItem.Separator,
            new TrayMenuItem("Stop forwarding", () => viewModel?.StopForwardingCommand.Execute(null), forwarding),
            TrayMenuItem.Separator,
            new TrayMenuItem("Exit", () => _ = ExitAsync(), exiting is null)
        ];
    }

    private void ToggleWindow()
    {
        if (window is null)
            return;
        if (window.IsShown)
            window.HideToTray();
        else
            window.ShowFromTray();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.StatusSummary) && viewModel is not null && exiting is null)
            tray?.SetTooltip($"{AppName} — {viewModel.StatusSummary}");
    }

    private static bool LoadMonochromeTrayIcon()
    {
        try
        {
            return Registry.GetValue(SettingsKey, MonochromeTrayIconSetting, 0) is 1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private void SetMonochromeTrayIcon(bool monochrome)
    {
        Registry.SetValue(SettingsKey, MonochromeTrayIconSetting, monochrome ? 1 : 0, RegistryValueKind.DWord);
        tray?.SetMonochrome(monochrome);
    }

    /* Matches the name the CLI shows in pairing steps (Node's os.hostname()). */
    private static string PcName()
    {
        try
        {
            return Dns.GetHostName();
        }
        catch (System.Net.Sockets.SocketException)
        {
            return Environment.MachineName;
        }
    }
}
