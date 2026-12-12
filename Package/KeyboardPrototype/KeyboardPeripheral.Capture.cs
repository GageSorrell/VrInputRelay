using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

internal sealed partial class KeyboardPeripheral
{
    private readonly SemaphoreSlim captureGate = new(1);
    private ExclusiveKeyboardCapture? capture;
    private Task captureWork = Task.CompletedTask;

    internal bool CaptureActive => Volatile.Read(ref capture) is { StopReason: null };

    internal async Task<KeyboardDevice> StartCaptureAsync()
    {
        await captureGate.WaitAsync();
        try
        {
            var device = await RequireReadyAsync();
            if (CaptureActive)
                return device;
            EnsureCaptureStopped();
            var output = await ResolveOutputAsync();
            if (!output.IsReady)
                throw new HelperCommandException("NotReady", "The selected device's connection changed.");
            var next = new ExclusiveKeyboardCapture();
            Volatile.Write(ref capture, next);
            await next.StartAsync();
            Volatile.Write(ref captureWork, ForwardAsync(next, output));
            return device;
        }
        finally
        {
            captureGate.Release();
        }
    }

    internal void RequestStopCapture(string reason) => Volatile.Read(ref capture)?.Stop(reason);

    internal async Task StopCaptureAsync(string reason)
    {
        RequestStopCapture(reason);
        await captureGate.WaitAsync();
        try
        {
            RequestStopCapture(reason);
            await captureWork;
        }
        finally
        {
            captureGate.Release();
        }
    }

    private void EnsureCaptureStopped()
    {
        if (CaptureActive || !Volatile.Read(ref captureWork).IsCompleted)
            throw new HelperCommandException("SessionActive", "Stop capture and wait for release before changing the target or sending a test key.");
    }

    private async Task<KeyboardOutput> ResolveOutputAsync()
    {
        var (peer, id) = await ResolveSelectedAsync();
        var session = peer.Session;
        await session.Operations.WaitAsync();
        try
        {
            if (!ReferenceEquals(session, peer.Session))
                throw new HelperCommandException("NotReady", "The selected device's connection changed.");
            var (input, _) = ReadyTarget(peer, id);
            return new KeyboardOutput(provider, input, id, peer, session);
        }
        finally
        {
            session.Operations.Release();
        }
    }

    private async Task ForwardAsync(ExclusiveKeyboardCapture active, KeyboardOutput output)
    {
        using var monitorStop = new CancellationTokenSource();
        var monitor = MonitorAsync();
        try
        {
            await foreach (var report in active.Reports.ReadAllAsync())
            {
                if (active.StopReason is not null)
                    break;
                await output.SendAsync(report);
            }
        }
        catch
        {
            active.Stop("Bluetooth input delivery failed");
        }
        finally
        {
            active.Stop("capture ended");
            monitorStop.Cancel();
            await monitor;
            Console.WriteLine($"Capture stopped ({active.StopReason}). Local typing restored.");
            await output.ReleaseAsync();
            await active.Finished;
            while (active.Reports.TryRead(out _))
            {
            }
            Changed?.Invoke("sessionStopped");
        }

        async Task MonitorAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
                while (await timer.WaitForNextTickAsync(monitorStop.Token))
                {
                    if (!ExclusiveKeyboardCapture.IsOnInputDesktop())
                    {
                        active.Stop("Windows input desktop changed");
                        return;
                    }
                    if (!output.IsReady)
                    {
                        active.Stop("selected Bluetooth host is no longer ready");
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (monitorStop.IsCancellationRequested)
            {
            }
            catch
            {
                active.Stop("could not check capture readiness");
            }
        }
    }

    private sealed class KeyboardOutput(GattServiceProvider provider, GattLocalCharacteristic input,
        string id, KeyboardPeer peer, KeyboardSession session)
    {
        private readonly KeyboardProtocol protocol = session.Protocol;
        private GattSubscribedClient? lastClient;

        private bool IsConnected => ReferenceEquals(session, peer.Session) &&
            peer.Device.ConnectionStatus == BluetoothConnectionStatus.Connected && peer.HasEncryptedBond;

        private bool CanSend(GattSubscribedClient? client) =>
            IsConnected && !session.Suspended && !session.NotificationFailed && session.Protocol == protocol &&
            provider.AdvertisementStatus == GattServiceProviderAdvertisementStatus.Started && CanNotify(client);

        internal bool IsReady => CanSend(FindSubscriber(input, id));

        internal async Task SendAsync(byte[] report, string? action = null)
        {
            await session.Operations.WaitAsync();
            try
            {
                var client = FindSubscriber(input, id);
                if (!CanSend(client))
                    throw new HelperCommandException("NotReady", "The selected device is no longer ready.");
                lastClient = client;
                session.InputReport = report;
                try
                {
                    await NotifyAsync(input, client!, report, action);
                }
                catch
                {
                    session.NotificationFailed = true;
                    throw;
                }
            }
            finally
            {
                session.Operations.Release();
            }
        }

        internal async Task ReleaseAsync()
        {
            if (lastClient is null)
                return;
            await session.Operations.WaitAsync();
            try
            {
                session.InputReport = KeyboardReport.Released;
                if (IsConnected)
                    await NotifyAsync(input, lastClient, KeyboardReport.Released, "Release");
                else
                    Console.Error.WriteLine("Release was interrupted by a disconnect.");
            }
            catch (Exception error)
            {
                session.NotificationFailed = true;
                Console.Error.WriteLine($"Release failed: {error.Message} (HRESULT 0x{error.HResult:X8})");
            }
            finally
            {
                session.Operations.Release();
            }
        }
    }
}
