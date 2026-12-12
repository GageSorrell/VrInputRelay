using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

/// <summary>A paired or subscribed host as reported to the console and the helper protocol.</summary>
internal sealed record KeyboardDevice(string Id, string Name, bool Paired, string Protection, bool Connected,
    bool ReportSubscribed, bool BootSubscribed, string Protocol, bool Suspended, string Readiness, bool Selected)
{
    internal bool Ready => Readiness == KeyboardReadiness.Ready;
}

/// <summary>
/// The encrypted BLE HID keyboard service. Diagnostics go to Console.Out, which service mode redirects to stderr.
/// </summary>
internal sealed partial class KeyboardPeripheral : IAsyncDisposable
{
    private const GattProtectionLevel Encrypted = GattProtectionLevel.EncryptionRequired;
    private static readonly byte[] Pressed = [0, 0, 0x04, 0, 0, 0, 0, 0]; // Keyboard A, no modifiers
    private static readonly byte[] ReportMap =
    [
        0x05, 0x01, // Generic Desktop usage page
        0x09, 0x06, // Keyboard
        0xA1, 0x01, // Application collection
        0x85, 0x01, // Report ID 1 (carried by the GATT Report Reference)
        0x05, 0x07, // Keyboard usage page
        0x19, 0xE0, 0x29, 0xE7, // Left Control through Right GUI
        0x15, 0x00, 0x25, 0x01, // Logical range 0..1
        0x75, 0x01, 0x95, 0x08, // Eight one-bit modifiers
        0x81, 0x02, // Input (data, variable, absolute)
        0x75, 0x08, 0x95, 0x01, // One reserved byte
        0x81, 0x01, // Input (constant)
        0x19, 0x00, 0x29, 0x73, // Key usage range through F24
        0x15, 0x00, 0x25, 0x73, // Logical range
        0x75, 0x08, 0x95, 0x06, // Six key usage bytes
        0x81, 0x00, // Input (data, array, absolute)
        0x05, 0x08, // LED usage page
        0x19, 0x01, 0x29, 0x05, // Num Lock through Kana
        0x15, 0x00, 0x25, 0x01,
        0x75, 0x01, 0x95, 0x05, // Five LED bits
        0x91, 0x02, // Output (data, variable, absolute)
        0x75, 0x03, 0x95, 0x01, // Three padding bits
        0x91, 0x01, // Output (constant)
        0xC0,       // End collection
    ];

    private readonly GattServiceProvider provider;
    private readonly GattLocalCharacteristic report;
    private readonly GattLocalCharacteristic boot;
    private readonly KeyboardPeers peers;
    private readonly QuestPairing pairing = new();
    private readonly SemaphoreSlim advertising = new(1);
    private TaskCompletionSource? pendingStart;
    private string? selectedId;

    private KeyboardPeripheral(GattServiceProvider provider, GattLocalCharacteristic report,
        GattLocalCharacteristic boot, KeyboardPeers peers)
    {
        this.provider = provider;
        this.report = report;
        this.boot = boot;
        this.peers = peers;
        provider.AdvertisementStatusChanged += OnAdvertisementStatusChanged;
        report.SubscribedClientsChanged += (sender, _) =>
        {
            Console.WriteLine($"Report subscriptions: {sender.SubscribedClients.Count}");
            Changed?.Invoke("subscriptions");
        };
        boot.SubscribedClientsChanged += (sender, _) =>
        {
            Console.WriteLine($"Boot subscriptions: {sender.SubscribedClients.Count}");
            Changed?.Invoke("subscriptions");
        };
    }

    /// <summary>Raised with a short reason when advertising or subscriptions change.</summary>
    internal event Action<string>? Changed;

    internal GattServiceProviderAdvertisementStatus AdvertisementStatus => provider.AdvertisementStatus;
    internal bool Discoverable { get; private set; }
    internal string? SelectedId => Volatile.Read(ref selectedId);

    internal static async Task<KeyboardPeripheral> CreateAsync()
    {
        var serviceResult = await GattServiceProvider.CreateAsync(Uuid(0x1812));
        Check(serviceResult.Error, "Create HID service 0x1812");
        var provider = serviceResult.ServiceProvider;

        await CreateCharacteristicAsync(provider.Service, 0x2A4A, GattCharacteristicProperties.Read,
            [0x11, 0x01, 0x00, 0x02]); // HID 1.11, country unspecified, normally connectable
        await CreateCharacteristicAsync(provider.Service, 0x2A4B, GattCharacteristicProperties.Read, ReportMap);
        var peers = new KeyboardPeers();
        var controlPoint = await CreateCharacteristicAsync(provider.Service, 0x2A4C,
            GattCharacteristicProperties.WriteWithoutResponse);
        BindWrite(controlPoint, peers, KeyboardAttribute.ControlPoint);
        var protocol = await CreateCharacteristicAsync(provider.Service, 0x2A4E,
            GattCharacteristicProperties.Read | GattCharacteristicProperties.WriteWithoutResponse);
        BindRead(protocol, peers, session => [(byte)session.Protocol]);
        BindWrite(protocol, peers, KeyboardAttribute.ProtocolMode);

        var report = await CreateCharacteristicAsync(provider.Service, 0x2A4D,
            GattCharacteristicProperties.Read | GattCharacteristicProperties.Notify);
        await AddReportReferenceAsync(report, 0x01);
        var boot = await CreateCharacteristicAsync(provider.Service, 0x2A22,
            GattCharacteristicProperties.Read | GattCharacteristicProperties.Notify);
        BindRead(report, peers, session => session.Protocol == KeyboardProtocol.Report ? session.InputReport : KeyboardReport.Released);
        BindRead(boot, peers, session => session.Protocol == KeyboardProtocol.Boot ? session.InputReport : KeyboardReport.Released);

        const GattCharacteristicProperties outputProperties = GattCharacteristicProperties.Read |
            GattCharacteristicProperties.Write | GattCharacteristicProperties.WriteWithoutResponse;
        var reportOutput = await CreateCharacteristicAsync(provider.Service, 0x2A4D, outputProperties);
        await AddReportReferenceAsync(reportOutput, 0x02);
        var bootOutput = await CreateCharacteristicAsync(provider.Service, 0x2A32, outputProperties);
        foreach (var output in new[] { reportOutput, bootOutput })
        {
            BindRead(output, peers, session => [session.Leds]);
            BindWrite(output, peers, KeyboardAttribute.Leds);
        }

        return new KeyboardPeripheral(provider, report, boot, peers);
    }

    /// <summary>Starts connectable advertising, restarting it when the discoverability differs.</summary>
    internal async Task StartAdvertisingAsync(bool discoverable)
    {
        await advertising.WaitAsync();
        try
        {
            if (provider.AdvertisementStatus == GattServiceProviderAdvertisementStatus.Started)
            {
                if (Discoverable == discoverable)
                    return;
                await StopAdvertisingCoreAsync();
            }

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref pendingStart, started);
            Console.WriteLine($"Advertising: requesting connectable{(discoverable ? " and discoverable" : "")} HID service 0x1812.");
            provider.StartAdvertising(new GattServiceProviderAdvertisingParameters
            {
                IsConnectable = true,
                IsDiscoverable = discoverable,
            });
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Discoverable = discoverable;
            }
            catch (TimeoutException error)
            {
                provider.StopAdvertising();
                throw new HelperCommandException("AdvertisingFailed",
                    $"HID advertising did not start within 15 seconds. Last status: {provider.AdvertisementStatus}.", error);
            }
            catch (InvalidOperationException error)
            {
                provider.StopAdvertising();
                throw new HelperCommandException("AdvertisingFailed", error.Message, error);
            }
            finally
            {
                Volatile.Write(ref pendingStart, null);
            }
        }
        finally
        {
            advertising.Release();
        }
    }

    internal async Task StartPairingAsync()
    {
        EnsureCaptureStopped();
        await StopPairingAsync();
        await StartAdvertisingAsync(discoverable: true);
        pairing.Start();
    }

    internal Task StopPairingAsync() => pairing.StopAsync();

    internal async Task StopAdvertisingAsync()
    {
        await advertising.WaitAsync();
        try
        {
            await StopPairingAsync();
            await StopAdvertisingCoreAsync();
        }
        finally
        {
            advertising.Release();
        }
    }

    private async Task StopAdvertisingCoreAsync()
    {
        await StopCaptureAsync("advertising stopped");
        if (provider.AdvertisementStatus is GattServiceProviderAdvertisementStatus.Created or
            GattServiceProviderAdvertisementStatus.Stopped)
            return;
        provider.StopAdvertising();
        // Restarting before WinRT reports Stopped can fail with a resource-in-use error.
        for (int attempt = 0; attempt < 50 && provider.AdvertisementStatus is
            GattServiceProviderAdvertisementStatus.Started or
            GattServiceProviderAdvertisementStatus.StartedWithoutAllAdvertisementData; attempt++)
            await Task.Delay(100);
    }

    private void OnAdvertisementStatusChanged(GattServiceProvider sender, GattServiceProviderAdvertisementStatusChangedEventArgs eventArgs)
    {
        Console.WriteLine($"Advertising: {eventArgs.Status} ({eventArgs.Error})");
        var started = Volatile.Read(ref pendingStart);
        if (started is not null)
        {
            if (eventArgs.Error != BluetoothError.Success)
                started.TrySetException(new InvalidOperationException($"Advertising failed: {eventArgs.Error}."));
            // WinRT can report Aborted with Success before the request transitions to Started.
            else if (eventArgs.Status == GattServiceProviderAdvertisementStatus.Started)
                started.TrySetResult();
            else if (eventArgs.Status == GattServiceProviderAdvertisementStatus.StartedWithoutAllAdvertisementData)
                started.TrySetException(new InvalidOperationException("Windows could not include all HID advertising data."));
        }
        Changed?.Invoke("advertising");
    }

    /// <summary>Lists paired BLE devices and current input subscribers.</summary>
    internal async Task<IReadOnlyList<KeyboardDevice>> GetDevicesAsync()
    {
        var paired = await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true));
        var reportIds = report.SubscribedClients.Select(client => client.Session.DeviceId.Id).ToArray();
        var bootIds = boot.SubscribedClients.Select(client => client.Session.DeviceId.Id).ToArray();
        var pairedById = paired.ToDictionary(device => device.Id, StringComparer.OrdinalIgnoreCase);
        var ids = pairedById.Keys.Concat(reportIds).Concat(bootIds).Distinct(StringComparer.OrdinalIgnoreCase);
        var devices = new List<KeyboardDevice>();
        foreach (string id in ids)
            devices.Add(await DescribeAsync(id, pairedById.GetValueOrDefault(id)));
        return devices;
    }

    private async Task<KeyboardDevice> DescribeAsync(string id, DeviceInformation? pairedInfo)
    {
        string selected = SelectedId ?? "";
        bool isSelected = string.Equals(id, selected, StringComparison.OrdinalIgnoreCase);
        var reportClient = FindSubscriber(report, id);
        var bootClient = FindSubscriber(boot, id);
        if (reportClient is null && bootClient is null)
        {
            var pairing = pairedInfo?.Pairing;
            return new KeyboardDevice(id, pairedInfo?.Name ?? id, pairedInfo is not null,
                pairing?.ProtectionLevel.ToString() ?? "Unknown", false, false, false,
                nameof(KeyboardProtocol.Report), false, KeyboardReadiness.NoSubscription, isSelected);
        }

        var peer = await peers.ResolveAsync(id);
        if (peer is null)
            return new KeyboardDevice(id, pairedInfo?.Name ?? id, pairedInfo is not null, "Unknown",
                false, reportClient is not null, bootClient is not null, nameof(KeyboardProtocol.Report), false,
                KeyboardReadiness.Unresolved, isSelected);

        var session = peer.Session;
        await session.Operations.WaitAsync();
        try
        {
            bool connected = peer.Device.ConnectionStatus == BluetoothConnectionStatus.Connected;
            var pairing = peer.Device.DeviceInformation.Pairing;
            string readiness = session.Readiness(peer.HasEncryptedBond, connected && ReferenceEquals(session, peer.Session),
                CanNotify(reportClient), CanNotify(bootClient));
            return new KeyboardDevice(id, peer.Device.Name, pairing.IsPaired, pairing.ProtectionLevel.ToString(), connected,
                reportClient is not null, bootClient is not null, session.Protocol.ToString(), session.Suspended,
                readiness, isSelected);
        }
        finally
        {
            session.Operations.Release();
        }
    }

    /// <summary>Selects a listed device as the only notification target.</summary>
    internal async Task<KeyboardDevice> SelectAsync(string id)
    {
        if (!string.Equals(SelectedId, id, StringComparison.OrdinalIgnoreCase))
            EnsureCaptureStopped();
        var device = (await GetDevicesAsync()).FirstOrDefault(candidate =>
            string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new HelperCommandException("UnknownDevice", "The device is neither paired nor subscribed.");
        Volatile.Write(ref selectedId, device.Id);
        return device with { Selected = true };
    }

    internal void ClearSelection() => Volatile.Write(ref selectedId, null);

    internal async Task<KeyboardDevice?> GetSelectedAsync()
    {
        string? id = SelectedId;
        if (id is null)
            return null;
        return (await GetDevicesAsync()).FirstOrDefault(candidate =>
            string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Removes the Windows bond for a device. Used to recover from a stale bond after a provider restart.</summary>
    internal async Task UnpairAsync(string id)
    {
        if (string.Equals(SelectedId, id, StringComparison.OrdinalIgnoreCase))
            await StopCaptureAsync("selected device unpaired");
        var info = await DeviceInformation.CreateFromIdAsync(id)
            ?? throw new HelperCommandException("UnknownDevice", "Windows could not find the device.");
        var result = await info.Pairing.UnpairAsync();
        if (result.Status is not (DeviceUnpairingResultStatus.Unpaired or DeviceUnpairingResultStatus.AlreadyUnpaired))
            throw new HelperCommandException("Bluetooth", $"Windows could not remove the bond: {result.Status}.");
        await peers.RemoveAsync(id);
        if (string.Equals(SelectedId, id, StringComparison.OrdinalIgnoreCase))
            ClearSelection();
    }

    /// <summary>Sends one press and release of the A key to the selected device.</summary>
    internal async Task SendTestKeyAsync()
    {
        EnsureCaptureStopped();
        var output = await ResolveOutputAsync();
        try
        {
            await output.SendAsync(Pressed, "Press");
            await Task.Delay(50);
        }
        finally
        {
            await output.ReleaseAsync();
        }
    }
    /// <summary>Throws a typed error unless the selected device is ready for input.</summary>
    internal async Task<KeyboardDevice> RequireReadyAsync()
    {
        if (SelectedId is null)
            throw new HelperCommandException("NoSelection", "Select a device before starting a session.");
        var device = await GetSelectedAsync()
            ?? throw new HelperCommandException("UnknownDevice", "The selected device is no longer paired or subscribed.");
        if (!device.Ready)
            throw new HelperCommandException("NotReady", $"The selected device is not ready: {device.Readiness}.");
        return device;
    }

    private async Task<(KeyboardPeer Peer, string Id)> ResolveSelectedAsync()
    {
        string id = SelectedId
            ?? throw new HelperCommandException("NoSelection", "Select a device before sending keys.");
        if (provider.AdvertisementStatus != GattServiceProviderAdvertisementStatus.Started)
            throw new HelperCommandException("NotReady", $"HID advertising is {provider.AdvertisementStatus}.");
        if (FindSubscriber(report, id) is null && FindSubscriber(boot, id) is null)
            throw new HelperCommandException("NotReady", "The selected device has no keyboard input subscription.");
        var peer = await peers.ResolveAsync(id)
            ?? throw new HelperCommandException("NotReady", "Windows could not resolve the selected device.");
        return (peer, id);
    }

    // Callers hold the session's operation lock.
    private (GattLocalCharacteristic Input, GattSubscribedClient Client) ReadyTarget(KeyboardPeer peer, string id)
    {
        var session = peer.Session;
        var reportClient = FindSubscriber(report, id);
        var bootClient = FindSubscriber(boot, id);
        bool connected = peer.Device.ConnectionStatus == BluetoothConnectionStatus.Connected;
        string readiness = session.Readiness(peer.HasEncryptedBond, connected && ReferenceEquals(session, peer.Session),
            CanNotify(reportClient), CanNotify(bootClient));
        if (readiness != KeyboardReadiness.Ready)
            throw new HelperCommandException("NotReady", $"The selected device is not ready: {readiness}.");
        return session.Protocol == KeyboardProtocol.Boot ? (boot, bootClient!) : (report, reportClient!);
    }

    public async ValueTask DisposeAsync()
    {
        await StopCaptureAsync("helper exiting");
        provider.AdvertisementStatusChanged -= OnAdvertisementStatusChanged;
        try
        {
            await StopAdvertisingAsync();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Stop advertising failed: {error.Message}");
        }
        await peers.DisposeAsync();
    }

    private static GattSubscribedClient? FindSubscriber(GattLocalCharacteristic input, string id) =>
        KeyboardSession.FindSubscriber(input.SubscribedClients, id, candidate => candidate.Session.DeviceId.Id);

    private static bool CanNotify(GattSubscribedClient? client)
    {
        if (client is null || client.Session.SessionStatus != GattSessionStatus.Active)
            return false;
        int max = client.MaxNotificationSize;
        // An ATT notification uses one opcode byte and two attribute-handle bytes.
        return (max == 0 ? client.Session.MaxPduSize - 3 : max) >= Pressed.Length;
    }

    private static async Task NotifyAsync(
        GattLocalCharacteristic input, GattSubscribedClient client, byte[] report, string? action)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        GattClientNotificationResult result;
        try
        {
            result = await input.NotifyValueAsync(report.AsBuffer(), client).AsTask(timeout.Token)
                .WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new HelperCommandException("Bluetooth", $"{action ?? "Input"} notification timed out for the selected subscriber.");
        }
        if (action is not null)
            Console.WriteLine($"{action} notification: {result.Status} (ATT error: {result.ProtocolError?.ToString("X2") ?? "none"})");
        if (result.Status != GattCommunicationStatus.Success)
            throw new HelperCommandException("Bluetooth", $"{action ?? "Input"} notification failed: {result.Status}.");
    }

    private static async Task<GattLocalCharacteristic> CreateCharacteristicAsync(
        GattLocalService service, ushort uuid, GattCharacteristicProperties properties, byte[]? value = null)
    {
        var parameters = new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = properties,
            ReadProtectionLevel = Encrypted,
            WriteProtectionLevel = Encrypted,
        };
        if (value is not null)
            parameters.StaticValue = value.AsBuffer();
        var result = await service.CreateCharacteristicAsync(Uuid(uuid), parameters);
        Check(result.Error, $"Create characteristic 0x{uuid:X4}");
        return result.Characteristic;
    }

    private static async Task AddReportReferenceAsync(GattLocalCharacteristic characteristic, byte reportType)
    {
        var reference = await characteristic.CreateDescriptorAsync(Uuid(0x2908), new GattLocalDescriptorParameters
        {
            ReadProtectionLevel = Encrypted,
            StaticValue = new byte[] { 0x01, reportType }.AsBuffer(),
        });
        Check(reference.Error, $"Create Report Reference for report type {reportType}");
    }

    private static void BindRead(GattLocalCharacteristic characteristic, KeyboardPeers peers,
        Func<KeyboardSession, byte[]> read)
    {
        characteristic.ReadRequested += async (_, args) =>
        {
            using var deferral = args.GetDeferral();
            try
            {
                var request = await args.GetRequestAsync();
                if (request is null)
                    return;
                var peer = await peers.ResolveAsync(args.Session.DeviceId.Id);
                if (peer is null)
                {
                    request.RespondWithProtocolError(0x0E); // Unlikely Error
                    return;
                }

                var session = peer.Session;
                await session.Operations.WaitAsync();
                try
                {
                    var value = read(session);
                    if (!ReferenceEquals(session, peer.Session))
                        request.RespondWithProtocolError(0x0E);
                    else if (request.Offset > value.Length)
                        request.RespondWithProtocolError(KeyboardSession.InvalidOffset);
                    else
                        request.RespondWithValue(value.AsBuffer());
                }
                finally
                {
                    session.Operations.Release();
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Read {characteristic.Uuid} failed: {error.Message} (HRESULT 0x{error.HResult:X8})");
            }
            finally
            {
                deferral.Complete();
            }
        };
    }

    private static void BindWrite(GattLocalCharacteristic characteristic, KeyboardPeers peers, KeyboardAttribute attribute)
    {
        characteristic.WriteRequested += async (_, args) =>
        {
            using var deferral = args.GetDeferral();
            try
            {
                var request = await args.GetRequestAsync();
                if (request is null)
                    return;
                var peer = await peers.ResolveAsync(args.Session.DeviceId.Id);
                byte? error = 0x0E; // Unlikely Error
                if (peer is not null)
                {
                    var session = peer.Session;
                    await session.Operations.WaitAsync();
                    try
                    {
                        if (ReferenceEquals(session, peer.Session))
                            error = session.Write(attribute, request.Offset, request.Value.ToArray());
                    }
                    finally
                    {
                        session.Operations.Release();
                    }
                }

                if (request.Option == GattWriteOption.WriteWithResponse)
                {
                    if (error is byte code)
                        request.RespondWithProtocolError(code);
                    else
                        request.Respond();
                }
                if (error is null)
                    Console.WriteLine($"{attribute} updated for {peer!.Device.Name}.");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Write {characteristic.Uuid} failed: {error.Message} (HRESULT 0x{error.HResult:X8})");
            }
            finally
            {
                deferral.Complete();
            }
        };
    }

    private static void Check(BluetoothError error, string operation)
    {
        if (error != BluetoothError.Success)
            throw new InvalidOperationException($"{operation} failed: {error}.");
    }

    private static Guid Uuid(ushort value) => BluetoothUuidHelper.FromShortId(value);
}
