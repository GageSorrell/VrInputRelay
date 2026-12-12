using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace VrInputRelay.Core.ViewModels;

/// <summary>Runs work on the UI thread.</summary>
public interface IUiDispatcher
{
    /// <summary>Queues an action to run on the UI thread.</summary>
    void Post(Action action);
}

/// <summary>How serious a notice is.</summary>
public enum NoticeSeverity
{
    /// <summary>Something happened that the user should know.</summary>
    Informational,

    /// <summary>Something finished.</summary>
    Success,

    /// <summary>Something needs attention but may recover on its own.</summary>
    Warning,

    /// <summary>Something failed.</summary>
    Error
}

/// <summary>Where guided pairing is.</summary>
public enum PairingStage
{
    /// <summary>Not pairing.</summary>
    None,

    /// <summary>Discoverable and waiting for a headset.</summary>
    Waiting,

    /// <summary>A headset connected but has not finished pairing.</summary>
    Confirming
}

/// <summary>Timing for <see cref="MainViewModel"/>.</summary>
public sealed record MainViewModelOptions
{
    /// <summary>How often status is refreshed while the window is open.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How often devices are checked while pairing.</summary>
    public TimeSpan PairingPollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long guided pairing waits for a new headset.</summary>
    public TimeSpan PairingTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>The clock for polling and pairing.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>
/// The desktop app's state: the service, Bluetooth radio, headsets, pairing,
/// forwarding, notices, and diagnostics. Every member is used on the UI thread;
/// service callbacks are posted there through <see cref="IUiDispatcher"/>.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private static readonly HashSet<string> SourceProperties =
    [
        nameof(Lifecycle), nameof(Adapter), nameof(HelperRunning), nameof(Advertising), nameof(Discoverable),
        nameof(IsForwarding), nameof(IsBusy), nameof(SelectedDevice), nameof(PairingStage), nameof(PairingStatus)
    ];

    private static readonly string[] DerivedProperties =
    [
        nameof(IsPairing), nameof(IsServiceFailed), nameof(IsServiceReady), nameof(ShowStart), nameof(HasDevices),
        nameof(CanChooseDevice), nameof(CanForgetDevice), nameof(CanStart), nameof(CanStop), nameof(CanPair), nameof(Radio), nameof(RadioOk),
        nameof(Headset), nameof(HeadsetOk), nameof(StatusSummary), nameof(StartHint), nameof(HasStartHint)
    ];

    private readonly IForwarderService service;
    private readonly IUiDispatcher dispatcher;
    private readonly MainViewModelOptions options;
    private readonly Func<Task>? resetBluetooth;
    private ITimer? poller;
    private CancellationTokenSource? pairing;
    private NoticeSource noticeSource;
    private string? selectedDeviceId;
    private bool stopRequested;
    private bool refreshing;
    private bool refreshAgain;
    private int refreshFailures;
    private int pollSkip;
    private int stateEvents;
    private bool disposed;

    [ObservableProperty]
    private ServiceLifecycle lifecycle;

    [ObservableProperty]
    private AdapterInfo? adapter;

    [ObservableProperty]
    private bool helperRunning;

    [ObservableProperty]
    private string advertising = "Unknown";

    [ObservableProperty]
    private bool discoverable;

    [ObservableProperty]
    private bool isForwarding;

    [ObservableProperty]
    private bool isBusy;

    [ObservableProperty]
    private DeviceItem? selectedDevice;

    [ObservableProperty]
    private PairingStage pairingStage;

    [ObservableProperty]
    private string pairingStatus = "";

    [ObservableProperty]
    private bool isNoticeOpen;

    [ObservableProperty]
    private NoticeSeverity noticeSeverity;

    [ObservableProperty]
    private string noticeTitle = "";

    [ObservableProperty]
    private string noticeMessage = "";

    [ObservableProperty]
    private IReadOnlyList<string> noticeSteps = [];

    [ObservableProperty]
    private string serviceVersion = "";

    /// <summary>Creates the view model and listens to the service.</summary>
    /// <param name="service">The supervised CLI.</param>
    /// <param name="dispatcher">Runs callbacks on the UI thread.</param>
    /// <param name="pcName">The name headsets see for this PC while pairing.</param>
    /// <param name="options">Timing; defaults suit the app.</param>
    /// <param name="resetBluetooth">Restarts the Windows Bluetooth radio when requested by the user.</param>
    public MainViewModel(IForwarderService service, IUiDispatcher dispatcher, string pcName,
        MainViewModelOptions? options = null, Func<Task>? resetBluetooth = null)
    {
        this.service = service;
        this.dispatcher = dispatcher;
        this.options = options ?? new MainViewModelOptions();
        this.resetBluetooth = resetBluetooth;
        PairingSteps = Guidance.PairingSteps(pcName);
        lifecycle = service.Lifecycle;
        service.LifecycleChanged += OnLifecycleChanged;
        service.EventReceived += OnServiceEvent;
        service.Diagnostic += OnDiagnostic;
    }

    private enum NoticeSource
    {
        None,
        Service,
        Status,
        Action,
        Session
    }

    /// <summary>Raised when forwarding ends without the user stopping it here, such as by Ctrl+Alt+F12.</summary>
    public event Action<string, string>? ForwardingEnded;

    /// <summary>Paired and subscribed headsets, in the service's order.</summary>
    public ObservableCollection<DeviceItem> Devices { get; } = [];

    /// <summary>Private, in-memory diagnostics.</summary>
    public DiagnosticsLog Diagnostics { get; } = new();

    /// <summary>The steps shown while pairing.</summary>
    public IReadOnlyList<string> PairingSteps { get; }

    /// <summary>Whether guided pairing is running.</summary>
    public bool IsPairing => PairingStage != PairingStage.None;

    /// <summary>Whether the service gave up and needs Retry.</summary>
    public bool IsServiceFailed => Lifecycle == ServiceLifecycle.Failed;

    /// <summary>Whether the service is reading commands.</summary>
    public bool IsServiceReady => Lifecycle == ServiceLifecycle.Ready;

    /// <summary>Whether to show Start rather than Stop.</summary>
    public bool ShowStart => !IsForwarding;

    /// <summary>Whether any headset is listed.</summary>
    public bool HasDevices => Devices.Count > 0;

    /// <summary>Whether the user may choose another headset now.</summary>
    public bool CanChooseDevice => IsServiceReady && HelperRunning && !IsForwarding && !IsBusy && !IsPairing && HasDevices;

    /// <summary>Whether the selected headset can be forgotten now.</summary>
    public bool CanForgetDevice => CanChooseDevice && SelectedDevice is not null;

    /// <summary>Whether forwarding can start: the service, radio, and selected headset are all ready.</summary>
    public bool CanStart => IsServiceReady
        && HelperRunning
        && Adapter?.IsUsable == true
        && !IsForwarding
        && !IsBusy
        && !IsPairing
        && SelectedDevice?.IsReady == true;

    /// <summary>Whether forwarding can be stopped from the app.</summary>
    public bool CanStop => IsForwarding && IsServiceReady;

    /// <summary>Whether guided pairing can start.</summary>
    public bool CanPair => IsServiceReady && !IsForwarding && !IsBusy && !IsPairing;

    /// <summary>Whether the user can restart Bluetooth and retry pairing.</summary>
    public bool CanRetryPairing => resetBluetooth is not null && IsServiceReady && !IsForwarding && !IsBusy;

    /// <summary>The Bluetooth radio's status.</summary>
    public StatusText Radio => Lifecycle switch
    {
        ServiceLifecycle.Ready => Adapter is null
            ? new StatusText("Checking Bluetooth", "Starting the Bluetooth helper…", [])
            : Guidance.Adapter(Adapter, Advertising, Discoverable),
        ServiceLifecycle.Restarting => new StatusText("Restarting", "The forwarding service is restarting…", []),
        ServiceLifecycle.Failed => new StatusText("Service stopped", "Bluetooth status is unavailable until the service runs.", []),
        ServiceLifecycle.ShuttingDown => new StatusText("Shutting down", "Restoring Windows typing and stopping Bluetooth.", []),
        _ => new StatusText("Starting", "Connecting to the forwarding service…", [])
    };

    /// <summary>Whether the radio can act as a keyboard now.</summary>
    public bool RadioOk => IsServiceReady && HelperRunning && Adapter?.IsUsable == true;

    /// <summary>The selected headset's status.</summary>
    public StatusText Headset
    {
        get
        {
            if (!IsServiceReady || Adapter is null)
                return new StatusText("Headset status unavailable", "Waiting for Bluetooth.", []);
            if (!HasDevices)
                return new StatusText("No headset paired", "Select Pair a headset to use this PC as your Quest's keyboard.", []);
            if (SelectedDevice is not { } device)
                return new StatusText("Choose a headset", "Pick the headset that should receive your typing.", []);
            if (IsForwarding)
                return new StatusText($"Forwarding to {device.Name}", "Windows typing is paused. Your keystrokes go to the headset.", []);
            return Guidance.Readiness(device.Name, device.Readiness)
                ?? new StatusText($"{device.Name} is ready", "Connected and listening for keyboard input.", []);
        }
    }

    /// <summary>Whether the selected headset can receive input.</summary>
    public bool HeadsetOk => IsServiceReady && Adapter is not null && SelectedDevice?.IsReady == true;

    /// <summary>A one-line summary for the notification area.</summary>
    public string StatusSummary => Lifecycle switch
    {
        ServiceLifecycle.Ready when IsForwarding => $"Forwarding to {SelectedDevice?.Name ?? "headset"}",
        ServiceLifecycle.Ready when CanStart => $"Ready for {SelectedDevice!.Name}",
        ServiceLifecycle.Ready => Headset.Title,
        ServiceLifecycle.Failed => "Service stopped",
        ServiceLifecycle.ShuttingDown => "Shutting down",
        _ => "Starting"
    };

    /// <summary>Why Start is unavailable, or empty.</summary>
    public string StartHint
    {
        get
        {
            if (IsForwarding || CanStart || IsBusy || IsPairing)
                return "";
            if (!IsServiceReady || !HelperRunning)
                return "Start is available once the forwarding service is running.";
            if (Adapter?.IsUsable != true)
                return "Start is available once Bluetooth is ready.";
            if (SelectedDevice is not { } device)
                return "Choose or pair a headset to start.";
            return $"Start is available when {device.Name} is ready.";
        }
    }

    /// <summary>Whether <see cref="StartHint"/> has text.</summary>
    public bool HasStartHint => StartHint.Length > 0;

    /// <summary>Refreshes status every <see cref="MainViewModelOptions.PollInterval"/>.</summary>
    public void StartPolling() =>
        poller ??= options.Time.CreateTimer(_ => dispatcher.Post(OnPoll), null, options.PollInterval, options.PollInterval);

    /// <summary>Reads status from the service. Overlapping calls are combined.</summary>
    public async Task RefreshAsync()
    {
        if (refreshing)
        {
            refreshAgain = true;
            return;
        }

        refreshing = true;
        try
        {
            do
            {
                refreshAgain = false;
                await RefreshOnceAsync();
            }
            while (refreshAgain && !disposed);
        }
        finally
        {
            refreshing = false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        poller?.Dispose();
        pairing?.Cancel();
        service.LifecycleChanged -= OnLifecycleChanged;
        service.EventReceived -= OnServiceEvent;
        service.Diagnostic -= OnDiagnostic;
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is { } name && SourceProperties.Contains(name))
            RaiseDerived();
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartForwardingAsync()
    {
        IsBusy = true;
        stopRequested = false;
        try
        {
            int seen = stateEvents;
            var result = await service.RequestAsync("session.start");
            ApplyStateIfCurrent(ServiceState.Parse(result), seen);
            ClearNotice(NoticeSource.Action);
            Diagnostics.Add("session", "Forwarding started.");
        }
        catch (ServiceProblemException error)
        {
            ShowProblem(NoticeSource.Action, "Could not start forwarding", error.Problem);
        }
        finally
        {
            IsBusy = false;
        }
        await RefreshAsync();
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopForwardingAsync()
    {
        stopRequested = true;
        try
        {
            int seen = stateEvents;
            var result = await service.RequestAsync("session.stop");
            ApplyStateIfCurrent(ServiceState.Parse(result), seen);
            Diagnostics.Add("session", "Forwarding stopped from the app.");
        }
        catch (ServiceProblemException error)
        {
            ShowProblem(NoticeSource.Action, "Could not stop forwarding", error.Problem with
            {
                Guidance = ["Press Ctrl+Alt+F12 to stop forwarding and restore Windows typing.", .. error.Problem.Guidance]
            });
        }
        finally
        {
            if (IsForwarding)
                stopRequested = false;
        }
        await RefreshAsync();
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task SendTestKeyAsync()
    {
        IsBusy = true;
        try
        {
            await service.RequestAsync("key.test");
            ShowNotice(NoticeSource.Action, NoticeSeverity.Success, "Test key sent",
                "The headset should have received the letter A.", []);
        }
        catch (ServiceProblemException error)
        {
            ShowProblem(NoticeSource.Action, "Could not send the test key", error.Problem);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SelectDeviceAsync(DeviceItem? device)
    {
        if (device is null || device.Is(selectedDeviceId) || !CanChooseDevice)
        {
            /* Put the list back on the real selection. */
            OnPropertyChanged(nameof(SelectedDevice));
            return;
        }

        IsBusy = true;
        try
        {
            await service.RequestAsync("device.select", new JsonObject { ["device"] = device.Id });
            selectedDeviceId = device.Id;
            SelectedDevice = device;
            ClearNotice(NoticeSource.Action);
            Diagnostics.Add("device", $"Selected {device.Name}.");
        }
        catch (ServiceProblemException error)
        {
            ShowProblem(NoticeSource.Action, "Could not choose that headset", error.Problem);
            OnPropertyChanged(nameof(SelectedDevice));
        }
        finally
        {
            IsBusy = false;
        }
        await RefreshAsync();
    }

    /// <summary>Removes the confirmed headset's Windows Bluetooth pairing.</summary>
    /// <param name="device">The headset the user confirmed.</param>
    public async Task ForgetDeviceAsync(DeviceItem device)
    {
        if (!CanForgetDevice || !device.Is(selectedDeviceId))
            return;

        IsBusy = true;
        try
        {
            await service.RequestAsync("device.unpair", new JsonObject { ["device"] = device.Id });
            if (device.Is(selectedDeviceId))
            {
                selectedDeviceId = null;
                SelectedDevice = null;
            }
            Devices.Remove(device);
            ShowNotice(NoticeSource.Action, NoticeSeverity.Success, "Headset forgotten",
                $"Windows removed the Bluetooth pairing for {device.Name}.", []);
        }
        catch (ServiceProblemException error)
        {
            ShowProblem(NoticeSource.Action, "Could not forget that headset", error.Problem);
        }
        finally
        {
            IsBusy = false;
        }
        await RefreshAsync();
    }

    [RelayCommand(CanExecute = nameof(CanPair))]
    private async Task PairAsync()
    {
        using var cancel = new CancellationTokenSource();
        pairing = cancel;
        PairingStatus = "Waiting for a headset to pair…";
        PairingStage = PairingStage.Waiting;
        ClearNotice(NoticeSource.Action);
        Diagnostics.Add("pairing", "Pairing started; this PC is discoverable.");
        try
        {
            var before = await ListDevicesAsync(cancel.Token);
            var readyBefore = before.Where(device => device.IsReady)
                .Select(device => device.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            await service.RequestAsync("pairing.start", cancellationToken: cancel.Token);
            var deadline = options.Time.GetUtcNow() + options.PairingTimeout;

            while (true)
            {
                await Task.Delay(options.PairingPollInterval, options.Time, cancel.Token);
                var devices = await ListDevicesAsync(cancel.Token);
                if (devices.FirstOrDefault(device => device.IsReady && !readyBefore.Contains(device.Id)) is { } paired)
                {
                    await service.RequestAsync("device.select", new JsonObject { ["device"] = paired.Id }, cancel.Token);
                    selectedDeviceId = paired.Id;
                    SyncDevices(devices);
                    ShowNotice(NoticeSource.Action, NoticeSeverity.Success, $"Paired with {paired.Name}",
                        "It is selected for forwarding. Select Start forwarding to type on the headset.", []);
                    Diagnostics.Add("pairing", $"Paired with {paired.Name}.");
                    break;
                }
                if (devices.Any(device => device.Readiness == "notEncrypted"))
                {
                    PairingStage = PairingStage.Confirming;
                    PairingStatus = "Compare the pairing code in VR Input Relay with the code on the headset.";
                }
                if (options.Time.GetUtcNow() >= deadline)
                {
                    ShowNotice(NoticeSource.Action, NoticeSeverity.Warning, "Pairing timed out",
                        "No new headset paired and connected in time.", PairingSteps);
                    Diagnostics.Add("pairing", "Pairing timed out.");
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Diagnostics.Add("pairing", "Pairing canceled.");
        }
        catch (ServiceProblemException error)
        {
            ShowProblem(NoticeSource.Action, "Pairing could not continue", error.Problem);
        }
        finally
        {
            try
            {
                await service.RequestAsync("pairing.stop");
            }
            catch (ServiceProblemException error)
            {
                Diagnostics.Add("pairing", $"Could not stop Windows pairing: {error.Problem.Message}");
            }
            pairing = null;
            PairingStage = PairingStage.None;
        }
        await RefreshAsync();
    }

    [RelayCommand]
    private void CancelPairing() => pairing?.Cancel();

    [RelayCommand(CanExecute = nameof(CanRetryPairing))]
    private async Task RetryPairingAsync()
    {
        if (!CanRetryPairing || resetBluetooth is null)
            return;

        IsBusy = true;
        try
        {
            pairing?.Cancel();
            if (PairCommand.ExecutionTask is { IsCompleted: false } previous)
                await previous;

            ClearNotice(NoticeSource.Action);
            Diagnostics.Add("pairing", "Restarting Bluetooth before retrying pairing.");
            await service.RequestAsync("advertising.stop");
            await resetBluetooth();
        }
        catch (ServiceProblemException error)
        {
            ShowProblem(NoticeSource.Action, "Could not retry pairing", error.Problem);
            await RefreshAsync();
            return;
        }
        finally
        {
            IsBusy = false;
        }

        if (!disposed && CanPair)
            await PairCommand.ExecuteAsync(null);
    }

    [RelayCommand(CanExecute = nameof(IsServiceFailed))]
    private Task RetryAsync()
    {
        Diagnostics.Add("service", "Retrying.");
        return service.RestartAsync();
    }

    [RelayCommand]
    private void DismissNotice() => IsNoticeOpen = false;

    partial void OnIsNoticeOpenChanged(bool value)
    {
        if (!value)
            noticeSource = NoticeSource.None;
    }

    private async Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken cancellationToken)
    {
        var devices = DeviceInfo.ParseList(await service.RequestAsync("devices", cancellationToken: cancellationToken));
        SyncDevices(devices);
        return devices;
    }

    private async Task RefreshOnceAsync()
    {
        if (disposed || Lifecycle != ServiceLifecycle.Ready)
            return;
        try
        {
            int seen = stateEvents;
            var status = ServiceStatus.Parse(await service.RequestAsync("status"));
            refreshFailures = 0;
            HelperRunning = true;
            Adapter = status.Adapter;
            SyncDevices(status.Devices);
            ApplyStateIfCurrent(status.State, seen);
            ClearNotice(NoticeSource.Status);
        }
        catch (ServiceCommandException error)
        {
            refreshFailures++;
            HelperRunning = false;
            Adapter = null;
            ShowProblem(NoticeSource.Status, "Bluetooth is not available", error.Problem);
        }
        catch (ServiceUnavailableException)
        {
            /* The lifecycle change explains it. */
        }
    }

    private void OnPoll()
    {
        if (disposed || Lifecycle != ServiceLifecycle.Ready || IsPairing || IsBusy || refreshing)
            return;
        if (pollSkip > 0)
        {
            pollSkip--;
            return;
        }
        /* Back off while the helper cannot start, so it is not relaunched every tick. */
        if (refreshFailures > 0)
            pollSkip = Math.Min(1 << Math.Min(refreshFailures, 4), 15) - 1;
        _ = RefreshAsync();
    }

    private void OnLifecycleChanged(ServiceLifecycle next, Problem? problem) => dispatcher.Post(() =>
    {
        if (disposed)
            return;
        Lifecycle = next;
        switch (next)
        {
            case ServiceLifecycle.Starting:
                Diagnostics.Add("service", "Starting the forwarding service.");
                ClearNotice(NoticeSource.Service);
                break;
            case ServiceLifecycle.Ready:
                Diagnostics.Add("service", "The forwarding service is ready.");
                ClearNotice(NoticeSource.Service);
                refreshFailures = 0;
                _ = RefreshAsync();
                break;
            case ServiceLifecycle.Restarting:
                LoseHelper("The forwarding service stopped, so Windows typing is restored.");
                Diagnostics.Add("service", problem?.Message ?? "Restarting the forwarding service.");
                ShowNotice(NoticeSource.Service, NoticeSeverity.Warning, "Restarting the forwarding service",
                    problem?.Message ?? "The forwarding service stopped unexpectedly.", problem?.Guidance ?? []);
                break;
            case ServiceLifecycle.Failed:
                LoseHelper("The forwarding service stopped, so Windows typing is restored.");
                Diagnostics.Add("service", problem?.Message ?? "The forwarding service failed.");
                ShowNotice(NoticeSource.Service, NoticeSeverity.Error, "The forwarding service is not running",
                    problem?.Message ?? "The forwarding service failed.", problem?.Guidance ?? []);
                break;
            case ServiceLifecycle.ShuttingDown:
                pairing?.Cancel();
                Diagnostics.Add("service", "Shutting down.");
                break;
            case ServiceLifecycle.Stopped:
                HelperRunning = false;
                IsForwarding = false;
                Diagnostics.Add("service", "Stopped.");
                break;
        }
    });

    private void OnServiceEvent(ServiceEvent message) => dispatcher.Post(() =>
    {
        if (!disposed)
            Apply(message);
    });

    private void OnDiagnostic(string category, string text)
    {
        /* Polling sends status every few seconds; leave it out so the log stays readable. */
        if (category == "command" && text is "status" or "devices")
            return;
        dispatcher.Post(() =>
        {
            if (!disposed)
                Diagnostics.Add(category, text);
        });
    }

    private void Apply(ServiceEvent message)
    {
        switch (message)
        {
            case ReadyEvent ready:
                ServiceVersion = ready.Version;
                Diagnostics.Add("event", $"Service {ready.Version} ready (protocol {ready.Protocol}).");
                break;
            case HelperStartedEvent started:
                Diagnostics.Add("event", $"Bluetooth helper started (process {started.Pid}) on {started.Adapter.Name}; radio {started.Adapter.Radio}.");
                HelperRunning = true;
                Adapter = started.Adapter;
                _ = RefreshAsync();
                break;
            case HelperStoppedEvent stopped:
                Diagnostics.Add("event", stopped.Requested
                    ? "Bluetooth helper stopped."
                    : $"Bluetooth helper exited: {stopped.Error?.Message ?? "no reason given"}");
                LoseHelper("The Bluetooth helper stopped, so Windows typing is restored.");
                if (!stopped.Requested && stopped.Error is { } error)
                    ShowProblem(NoticeSource.Status, "The Bluetooth helper stopped", error);
                break;
            case StateChangedEvent changed:
                stateEvents++;
                Diagnostics.Add("state", Describe(changed.State, changed.Reason));
                ApplyState(changed.State);
                _ = RefreshAsync();
                break;
            case SelectionNotRestoredEvent notRestored:
                Diagnostics.Add("event", $"Saved headset not restored: {notRestored.Message}");
                ShowNotice(NoticeSource.Action, NoticeSeverity.Warning, "Your saved headset is not available",
                    notRestored.Message, ["Choose a headset below, or pair it again."]);
                break;
            case ServiceErrorEvent failed:
                Diagnostics.Add("event", $"{failed.Problem.Code}: {failed.Problem.Message}");
                ShowProblem(NoticeSource.Status, "The Bluetooth helper could not start", failed.Problem);
                break;
            case ProtocolErrorEvent protocol:
                Diagnostics.Add("event", $"{protocol.Source} {protocol.Code}: {protocol.Message}");
                break;
            case UnknownEvent unknown:
                Diagnostics.Add("event", $"Ignored unknown event {unknown.Name}.");
                break;
        }
    }

    /*
     * A result's state was read when the command ran. A state event that arrived
     * while waiting for it is newer, so the result's state is dropped and status
     * is read again instead. Without this, a status read just before Ctrl+Alt+F12
     * would briefly show forwarding again after the release.
     */
    private void ApplyStateIfCurrent(ServiceState state, int seen)
    {
        if (stateEvents == seen)
            ApplyState(state);
        else
            refreshAgain = true;
    }

    private void ApplyState(ServiceState state)
    {
        bool wasForwarding = IsForwarding;
        Advertising = state.Advertising;
        Discoverable = state.Discoverable;
        selectedDeviceId = state.SelectedDeviceId;
        SelectedDevice = Devices.FirstOrDefault(device => device.Is(selectedDeviceId));
        IsForwarding = state.SessionActive;

        if (wasForwarding && !state.SessionActive)
        {
            if (stopRequested)
            {
                stopRequested = false;
                ClearNotice(NoticeSource.Session);
            }
            else
            {
                EndForwardingUnexpectedly(
                    "Windows typing is restored. Ctrl+Alt+F12, a headset disconnect, or locking Windows ends forwarding.");
            }
        }
        else if (!wasForwarding && state.SessionActive)
        {
            ClearNotice(NoticeSource.Session);
        }
    }

    private void LoseHelper(string reason)
    {
        bool wasForwarding = IsForwarding;
        pairing?.Cancel();
        HelperRunning = false;
        Adapter = null;
        IsForwarding = false;
        stopRequested = false;
        SyncDevices([]);
        if (wasForwarding)
            EndForwardingUnexpectedly(reason);
    }

    private void EndForwardingUnexpectedly(string message)
    {
        const string title = "Forwarding stopped";
        Diagnostics.Add("session", $"Forwarding ended: {message}");
        ShowNotice(NoticeSource.Session, NoticeSeverity.Informational, title, message, []);
        ForwardingEnded?.Invoke(title, message);
    }

    private void SyncDevices(IReadOnlyList<DeviceInfo> devices)
    {
        bool sameOrder = devices.Count == Devices.Count
            && devices.Zip(Devices).All(pair => pair.Second.Is(pair.First.Id));
        if (sameOrder)
        {
            for (int index = 0; index < devices.Count; index++)
                Devices[index].Update(devices[index]);
        }
        else
        {
            for (int index = Devices.Count - 1; index >= 0; index--)
            {
                if (!devices.Any(device => Devices[index].Is(device.Id)))
                    Devices.RemoveAt(index);
            }
            for (int index = 0; index < devices.Count; index++)
            {
                int existing = IndexOf(devices[index].Id);
                if (existing < 0)
                {
                    Devices.Insert(index, new DeviceItem(devices[index]));
                }
                else
                {
                    if (existing != index)
                        Devices.Move(existing, index);
                    Devices[index].Update(devices[index]);
                }
            }
        }

        SelectedDevice = Devices.FirstOrDefault(device => device.Is(selectedDeviceId));
        if (!sameOrder)
        {
            /* A list that changed shape may have cleared the view's selection. */
            OnPropertyChanged(nameof(SelectedDevice));
        }
        RaiseDerived();
    }

    private int IndexOf(string id)
    {
        for (int index = 0; index < Devices.Count; index++)
        {
            if (Devices[index].Is(id))
                return index;
        }
        return -1;
    }

    private void ShowProblem(NoticeSource source, string title, Problem problem) =>
        ShowNotice(source, NoticeSeverity.Error, title, problem.Message, problem.Guidance);

    private void ShowNotice(NoticeSource source, NoticeSeverity severity, string title, string message, IReadOnlyList<string> steps)
    {
        NoticeSeverity = severity;
        NoticeTitle = title;
        NoticeMessage = message;
        NoticeSteps = steps;
        IsNoticeOpen = true;
        noticeSource = source;
    }

    private void ClearNotice(NoticeSource source)
    {
        if (noticeSource == source && source != NoticeSource.None)
            IsNoticeOpen = false;
    }

    private void RaiseDerived()
    {
        foreach (string name in DerivedProperties)
            base.OnPropertyChanged(new PropertyChangedEventArgs(name));
        StartForwardingCommand.NotifyCanExecuteChanged();
        StopForwardingCommand.NotifyCanExecuteChanged();
        SendTestKeyCommand.NotifyCanExecuteChanged();
        PairCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanRetryPairing));
        RetryPairingCommand.NotifyCanExecuteChanged();
        RetryCommand.NotifyCanExecuteChanged();
    }

    private static string Describe(ServiceState state, string reason) =>
        $"{reason}: advertising {state.Advertising}{(state.Discoverable ? " (discoverable)" : "")}, " +
        $"session {(state.SessionActive ? "active" : "idle")}, {(state.SelectedDeviceId is null ? "no headset selected" : "headset selected")}.";
}
