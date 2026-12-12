using System.Windows.Forms;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

/// <summary>Initiates a Windows pairing ceremony while the headset is discoverable.</summary>
internal sealed class QuestPairing
{
    private const string IsPaired = "System.Devices.Aep.IsPaired";
    private const string CanPair = "System.Devices.Aep.CanPair";
    private CancellationTokenSource? cancellation;
    private Task? operation;

    // The helper serializes the start and stop commands.
    internal void Start()
    {
        cancellation = new CancellationTokenSource();
        operation = RunAsync(cancellation.Token);
    }

    internal async Task StopAsync()
    {
        if (cancellation is null)
            return;

        cancellation.Cancel();
        await operation!;
        cancellation.Dispose();
        cancellation = null;
        operation = null;
    }

    private static async Task RunAsync(CancellationToken cancel)
    {
        try
        {
            await DiscoverAndPairAsync(cancel);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Windows pairing failed: {error.Message}");
        }
    }

    private static async Task DiscoverAndPairAsync(CancellationToken cancel)
    {
        var found = new TaskCompletionSource<DeviceInformation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = DeviceInformation.CreateWatcher(BluetoothLEDevice.GetDeviceSelectorFromPairingState(false),
            [IsPaired, CanPair], DeviceInformationKind.AssociationEndpoint);
        var devices = new Dictionary<string, DeviceInformation>(StringComparer.OrdinalIgnoreCase);
        var gate = new Lock();
        watcher.Added += (_, device) =>
        {
            lock (gate)
            {
                devices[device.Id] = device;
                Check(device);
            }
        };
        watcher.Updated += (_, update) =>
        {
            lock (gate)
            {
                if (devices.TryGetValue(update.Id, out var device))
                {
                    device.Update(update);
                    Check(device);
                }
            }
        };
        watcher.Removed += (_, update) =>
        {
            lock (gate)
                devices.Remove(update.Id);
        };
        watcher.Stopped += (_, _) =>
        {
            if (!cancel.IsCancellationRequested)
                found.TrySetException(new InvalidOperationException("Windows stopped scanning for Bluetooth headsets."));
        };
        watcher.Start();
        try
        {
            var device = await found.Task.WaitAsync(cancel);
            await PairAsync(device, cancel);
        }
        finally
        {
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                watcher.Stop();
        }

        void Check(DeviceInformation device)
        {
            if (device.Pairing.CanPair && !device.Pairing.IsPaired &&
                (device.Name.StartsWith("Quest ", StringComparison.OrdinalIgnoreCase) ||
                 device.Name.StartsWith("Meta Quest ", StringComparison.OrdinalIgnoreCase)))
                found.TrySetResult(device);
        }
    }

    private static async Task PairAsync(DeviceInformation device, CancellationToken cancel)
    {
        Console.WriteLine($"Starting Windows pairing with {device.Name}.");
        using var ceremony = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var promptCancellation = ceremony.Token;
        var pairing = device.Pairing.Custom;
        pairing.PairingRequested += OnPairingRequested;
        try
        {
            // Start before the headset requests a bond so the app owns numeric confirmation.
            var result = await pairing.PairAsync(DevicePairingKinds.ConfirmPinMatch,
                DevicePairingProtectionLevel.EncryptionAndAuthentication).AsTask(cancel);
            Console.WriteLine($"Windows pairing result for {device.Name}: {result.Status}.");
        }
        finally
        {
            pairing.PairingRequested -= OnPairingRequested;
            await ceremony.CancelAsync();
        }

        async void OnPairingRequested(DeviceInformationCustomPairing sender, DevicePairingRequestedEventArgs args)
        {
            using var deferral = args.GetDeferral();
            try
            {
                if (args.PairingKind == DevicePairingKinds.ConfirmPinMatch &&
                    await ConfirmAsync(device.Name, args.Pin, promptCancellation) &&
                    !promptCancellation.IsCancellationRequested)
                    args.Accept();
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Could not confirm Windows pairing: {error.Message}");
            }
            finally
            {
                deferral.Complete();
            }
        }
    }

    private static Task<bool> ConfirmAsync(string name, string pin, CancellationToken cancel)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                if (cancel.IsCancellationRequested)
                {
                    result.SetResult(false);
                    return;
                }

                Application.EnableVisualStyles();
                var pair = new TaskDialogButton("Pair");
                var page = new TaskDialogPage
                {
                    Caption = "VR Input Relay",
                    Heading = $"Pair with {name}?",
                    Text = $"Confirm that {pin} matches the code shown on the headset, then select Pair on both devices.",
                    AllowCancel = true,
                    Buttons = { pair, TaskDialogButton.Cancel },
                    DefaultButton = TaskDialogButton.Cancel,
                };
                // The modal dialog pumps this STA timer, so cancellation closes it on its own thread.
                using var timer = new System.Windows.Forms.Timer { Interval = 150 };
                timer.Tick += (_, _) =>
                {
                    if (cancel.IsCancellationRequested)
                        page.BoundDialog?.Close();
                };
                timer.Start();
                result.SetResult(TaskDialog.ShowDialog(page) == pair);
            }
            catch (Exception error)
            {
                result.SetException(error);
            }
        }) { IsBackground = true, Name = "Bluetooth pairing confirmation" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }
}
