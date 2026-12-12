using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

internal sealed class KeyboardPeer(BluetoothLEDevice device) : IDisposable
{
    private KeyboardSession session = new();

    internal BluetoothLEDevice Device { get; } = device;
    internal KeyboardSession Session => Volatile.Read(ref session);
    internal bool HasEncryptedBond
    {
        get
        {
            var pairing = Device.DeviceInformation.Pairing;
            return pairing.IsPaired && pairing.ProtectionLevel is
                DevicePairingProtectionLevel.Encryption or DevicePairingProtectionLevel.EncryptionAndAuthentication;
        }
    }

    internal void WatchConnection() => Device.ConnectionStatusChanged += OnConnectionChanged;

    private void OnConnectionChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
            Interlocked.Exchange(ref session, new KeyboardSession());
    }

    public void Dispose()
    {
        Device.ConnectionStatusChanged -= OnConnectionChanged;
        Device.Dispose();
    }
}

internal sealed class KeyboardPeers : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<string, KeyboardPeer> peers = new(StringComparer.OrdinalIgnoreCase);
    private bool disposed;

    internal async Task<KeyboardPeer?> ResolveAsync(string id)
    {
        await gate.WaitAsync();
        try
        {
            if (disposed)
                return null;
            if (peers.TryGetValue(id, out var peer))
                return peer;

            var device = await BluetoothLEDevice.FromIdAsync(id);
            if (device is null)
                return null;

            // Retain the WinRT device while the provider runs. Disposing the last reference can drop the link.
            peer = new KeyboardPeer(device);
            peer.WatchConnection();
            peers.Add(id, peer);
            return peer;
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task RemoveAsync(string id)
    {
        await gate.WaitAsync();
        try
        {
            if (peers.Remove(id, out var peer))
                peer.Dispose();
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            disposed = true;
            foreach (var peer in peers.Values)
                peer.Dispose();
            peers.Clear();
        }
        finally
        {
            gate.Release();
        }
    }
}
