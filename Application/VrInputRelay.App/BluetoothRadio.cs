using VrInputRelay.Core;
using Windows.Devices.Bluetooth;
using Windows.Devices.Radios;

namespace VrInputRelay.App;

/// <summary>Restarts the default Bluetooth adapter used by the input relay.</summary>
internal static class BluetoothRadio
{
    internal static async Task ResetAsync()
    {
        try
        {
            var access = await Radio.RequestAccessAsync();
            if (access != RadioAccessStatus.Allowed)
                throw Failure($"Windows denied Bluetooth radio access ({access}).");

            var adapter = await BluetoothAdapter.GetDefaultAsync();
            var radio = adapter is null ? null : await adapter.GetRadioAsync();
            if (radio is null)
                throw Failure("Windows could not find the default Bluetooth radio.");

            if (radio.State == RadioState.On)
            {
                await RequestStateAsync(radio, RadioState.Off);
                try
                {
                    await WaitForStateAsync(radio, RadioState.Off);
                }
                finally
                {
                    await RequestStateAsync(radio, RadioState.On);
                    await WaitForStateAsync(radio, RadioState.On);
                }
            }
            else
            {
                await RequestStateAsync(radio, RadioState.On);
                await WaitForStateAsync(radio, RadioState.On);
            }
        }
        catch (Exception error) when (error is not ServiceCommandException)
        {
            throw Failure(error.Message);
        }
    }

    private static async Task RequestStateAsync(Radio radio, RadioState state)
    {
        var result = await radio.SetStateAsync(state);
        if (result != RadioAccessStatus.Allowed)
            throw Failure($"Windows could not turn Bluetooth {state.ToString().ToLowerInvariant()} ({result}).");
    }

    private static async Task WaitForStateAsync(Radio radio, RadioState state)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            while (radio.State != state)
                await Task.Delay(100, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            throw Failure($"Bluetooth did not switch to {state.ToString().ToLowerInvariant()} in time.");
        }
    }

    private static ServiceCommandException Failure(string message) => new(new Problem("BluetoothResetFailed", message,
        ["Turn Bluetooth off and on in Windows Settings, then select Pair a headset to try again."]));
}
