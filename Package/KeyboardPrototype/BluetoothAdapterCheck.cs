using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

internal sealed record AdapterInfo(string Name, string Radio, bool LowEnergy, bool PeripheralRole)
{
    internal string? Problem => !LowEnergy || !PeripheralRole
        ? "The default Bluetooth adapter cannot act as a BLE peripheral."
        : Radio != nameof(RadioState.On) ? "The default Bluetooth radio must be on." : null;
}

internal static class BluetoothAdapterCheck
{
    /// <summary>Reads the default adapter. Throws a typed error when Windows reports no adapter.</summary>
    internal static async Task<AdapterInfo> ReadAsync()
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync()
            ?? throw new HelperCommandException("AdapterUnavailable", "Windows has no default Bluetooth adapter.");
        const string instanceIdProperty = "System.Devices.DeviceInstanceId";
        var info = await DeviceInformation.CreateFromIdAsync(adapter.DeviceId, [instanceIdProperty]);
        var radio = await adapter.GetRadioAsync();
        bool isAsus = info.Properties.TryGetValue(instanceIdProperty, out var property)
            && property is string instanceId
            && instanceId.StartsWith(@"USB\VID_0B05&PID_190E\", StringComparison.OrdinalIgnoreCase);
        return new AdapterInfo(isAsus ? "ASUS USB-BT500" : info.Name, radio?.State.ToString() ?? "Unavailable",
            adapter.IsLowEnergySupported, adapter.IsPeripheralRoleSupported);
    }
}
