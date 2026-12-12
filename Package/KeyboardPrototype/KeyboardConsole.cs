/// <summary>The human-operated console used for hardware checks. Advertises discoverably on start.</summary>
internal static class KeyboardConsole
{
    internal static async Task RunAsync()
    {
        await using var peripheral = await KeyboardPeripheral.CreateAsync();
        await peripheral.StartAdvertisingAsync(discoverable: true);

        IReadOnlyList<KeyboardDevice> listed = [];
        using var exiting = new CancellationTokenSource();
        Console.WriteLine("Commands: status, select <device number>, test [device number], start, stop, quit");
        await ShowStatusAsync();
        Console.CancelKeyPress += OnCancel;
        try
        {
            await ReadCommandsAsync();
        }
        catch (OperationCanceledException) when (exiting.IsCancellationRequested)
        {
        }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
            await peripheral.StopCaptureAsync("helper exiting");
        }

        void OnCancel(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            peripheral.RequestStopCapture("helper exiting");
            exiting.Cancel();
        }

        async Task ReadCommandsAsync()
        {
            while (await Task.Run(Console.ReadLine).WaitAsync(exiting.Token) is { } line)
            {
                var command = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                try
                {
                    switch (command)
                    {
                        case []:
                            break;
                        case ["quit"]:
                            return;
                        case ["status"]:
                            await ShowStatusAsync();
                            break;
                        case ["select", var number]:
                            await SelectAsync(number);
                            break;
                        case ["test", var number]:
                            await SelectAsync(number);
                            await peripheral.SendTestKeyAsync();
                            break;
                        case ["test"]:
                            await peripheral.SendTestKeyAsync();
                            break;
                        case ["start"]:
                            await peripheral.StartCaptureAsync();
                            Console.WriteLine("Capture active. Press Ctrl+Alt+F12 to restore local typing.");
                            break;
                        case ["stop"]:
                            await peripheral.StopCaptureAsync("stop command");
                            break;
                        default:
                            Console.Error.WriteLine("Use status, select <device number>, test [device number], start, stop, or quit.");
                            break;
                    }
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"{error.Message} (HRESULT 0x{error.HResult:X8})");
                }
            }
        }

        async Task SelectAsync(string number)
        {
            if (!int.TryParse(number, out int index) || index < 1 || index > listed.Count)
                throw new InvalidOperationException("Select a device number from status.");
            await peripheral.SelectAsync(listed[index - 1].Id);
            Console.WriteLine($"Selected device {index}.");
        }

        async Task ShowStatusAsync()
        {
            Console.WriteLine(peripheral.CaptureActive ? "Capture: active" : "Capture: stopped");
            Console.WriteLine($"Advertising: {peripheral.AdvertisementStatus}");
            listed = await peripheral.GetDevicesAsync();
            Console.WriteLine($"Paired BLE devices: {listed.Count(device => device.Paired)}. " +
                $"Report subscriptions: {listed.Count(device => device.ReportSubscribed)}. " +
                $"Boot subscriptions: {listed.Count(device => device.BootSubscribed)}.");
            for (int index = 0; index < listed.Count; index++)
            {
                var device = listed[index];
                string selected = device.Selected ? " [selected]" : "";
                Console.WriteLine(device.ReportSubscribed || device.BootSubscribed
                    ? $"  {index + 1}. {device.Name}{selected} | paired: {device.Paired} | protection: {device.Protection} | " +
                      $"link: {(device.Connected ? "Connected" : "Disconnected")} | mode: {device.Protocol} | " +
                      $"suspended: {device.Suspended} | {(device.Ready ? $"ready ({device.Protocol})" : $"waiting ({device.Readiness})")}"
                    : $"  {index + 1}. {device.Name}{selected} | paired | no input subscription | waiting");
            }
        }
    }
}
