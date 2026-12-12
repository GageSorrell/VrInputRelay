using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using VrInputRelay.Core.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;

namespace VrInputRelay.App;

/// <summary>The main window. Closing it hides it to the notification area.</summary>
public sealed partial class MainWindow : Window
{
    private readonly Func<Task> quit;

    /// <summary>Creates the window for a view model.</summary>
    /// <param name="viewModel">The app state.</param>
    /// <param name="quit">Shuts the app down.</param>
    /// <param name="monochromeTrayIcon">The saved tray icon preference.</param>
    /// <param name="setMonochromeTrayIcon">Saves and applies the tray icon preference.</param>
    internal MainWindow(MainViewModel viewModel, Func<Task> quit, bool monochromeTrayIcon, Action<bool> setMonochromeTrayIcon)
    {
        ViewModel = viewModel;
        this.quit = quit;
        InitializeComponent();
        MonochromeTrayIconSwitch.IsOn = monochromeTrayIcon;
        MonochromeTrayIconSwitch.Toggled += (_, _) =>
        {
            bool enabled = MonochromeTrayIconSwitch.IsOn;
            if (enabled == monochromeTrayIcon)
                return;
            try
            {
                setMonochromeTrayIcon(enabled);
                monochromeTrayIcon = enabled;
                TrayIconSettingsError.IsOpen = false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
            {
                MonochromeTrayIconSwitch.IsOn = monochromeTrayIcon;
                TrayIconSettingsError.IsOpen = true;
            }
        };

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "App.ico"));
        PlaceOnScreen(560, 800);
        AppWindow.Closing += OnClosing;
        ViewModel.Diagnostics.Entries.CollectionChanged += OnDiagnosticAdded;
    }

    /// <summary>The app state.</summary>
    public MainViewModel ViewModel { get; }

    /// <summary>When true, closing really closes the window instead of hiding it.</summary>
    public bool AllowClose { get; set; }

    /// <summary>Raised when the window hides to the notification area.</summary>
    public event Action? HiddenToTray;

    /// <summary>Whether the window is on screen.</summary>
    public bool IsShown => AppWindow.IsVisible;

    /// <summary>Hides the window; the app keeps running in the notification area.</summary>
    public void HideToTray()
    {
        AppWindow.Hide();
        HiddenToTray?.Invoke();
    }

    /// <summary>Shows, restores, and focuses the window.</summary>
    public void ShowFromTray()
    {
        AppWindow.Show(true);
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore(true);
        Activate();
        SetForegroundWindow(Win32Interop.GetWindowFromWindowId(AppWindow.Id));
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (AllowClose)
            return;
        args.Cancel = true;
        HideToTray();
    }

    private void PlaceOnScreen(int width, int height)
    {
        double scale = GetDpiForWindow(Win32Interop.GetWindowFromWindowId(AppWindow.Id)) / 96.0;
        var size = new SizeInt32((int)(width * scale), (int)(height * scale));
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        size.Width = Math.Min(size.Width, area.Width);
        size.Height = Math.Min(size.Height, area.Height);
        AppWindow.MoveAndResize(new RectInt32(
            area.X + (area.Width - size.Width) / 2,
            area.Y + (area.Height - size.Height) / 2,
            size.Width,
            size.Height));
    }

    private void OnDeviceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        /* Only a choice the user made differs from the view model's selection. */
        if (DeviceList.SelectedItem is DeviceItem device && !ReferenceEquals(device, ViewModel.SelectedDevice))
            ViewModel.SelectDeviceCommand.Execute(device);
    }

    private async void OnForgetHeadset(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanForgetDevice || ViewModel.SelectedDevice is not { } device)
            return;

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = $"Forget {device.Name}?",
            Content = "This removes the headset's Bluetooth pairing from Windows. To pair again, remove this PC's keyboard entry on the headset first.",
            PrimaryButtonText = "Forget",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await ViewModel.ForgetDeviceAsync(device);
    }

    private async void OnRetryPairing(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "Reset Bluetooth and pair?",
            Content = "This briefly disconnects devices using the Windows Bluetooth adapter. After Bluetooth restarts, select this PC’s keyboard entry on the headset again.",
            PrimaryButtonText = "Reset and pair",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await ViewModel.RetryPairingCommand.ExecuteAsync(null);
    }

    private void OnDiagnosticAdded(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems?[0] is { } entry && DiagnosticsList.IsLoaded)
            DiagnosticsList.ScrollIntoView(entry);
    }

    private void OnCopyDiagnostics(object sender, RoutedEventArgs e)
    {
        var package = new DataPackage();
        package.SetText(ViewModel.Diagnostics.Export());
        Clipboard.SetContent(package);
    }

    private async void OnQuit(object sender, RoutedEventArgs e) => await quit();

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);
}
