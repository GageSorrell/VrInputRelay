using System.Diagnostics;
using System.Text.Json;

/// <summary>
/// Runs the helper as a child of the Node runtime. Commands are handled one at a time.
/// The helper exits when stdin closes, the parent process exits, or a shutdown command arrives.
/// Every exit path ends the session and stops advertising.
/// </summary>
internal sealed class HelperService(ProtocolWriter writer, AdapterInfo adapter, KeyboardPeripheral peripheral)
{
    private readonly SemaphoreSlim commands = new(1);

    internal static async Task<int> RunAsync(ProtocolWriter writer, AdapterInfo adapter, TextReader input, int? parentPid)
    {
        KeyboardPeripheral peripheral;
        try
        {
            peripheral = await KeyboardPeripheral.CreateAsync();
        }
        catch (Exception error)
        {
            Fatal(writer, "ProviderFailed", error.Message);
            return HelperExit.ProviderFailed;
        }

        await using (peripheral)
        {
            var service = new HelperService(writer, adapter, peripheral);
            return await service.RunAsync(input, parentPid);
        }
    }

    internal static void Fatal(ProtocolWriter writer, string code, string message) => writer.Event("fatal", json =>
    {
        json.WriteString("code", code);
        json.WriteString("message", message);
    });

    private async Task<int> RunAsync(TextReader input, int? parentPid)
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (parentPid is int pid)
            _ = WatchParentAsync(pid, stopped);

        peripheral.Changed += OnPeripheralChanged;
        writer.Event("hello", json =>
        {
            json.WriteNumber("protocol", HelperProtocol.Version);
            json.WriteNumber("pid", Environment.ProcessId);
            WriteAdapter(json);
        });

        var reader = new BoundedLineReader(input);
        try
        {
            while (!stopped.Task.IsCompleted)
            {
                // Pipe reads on Windows ignore cancellation, so race the read against the parent watch instead.
                var read = reader.ReadAsync(CancellationToken.None);
                if (await Task.WhenAny(read, stopped.Task) != read)
                {
                    Console.Error.WriteLine("Parent process exited; shutting down.");
                    break;
                }

                if (await read is not { } line)
                    break; // stdin closed: the parent is gone or finished with the helper.
                if (line.TooLong)
                {
                    ProtocolError("LineTooLong", $"A command line exceeded {HelperProtocol.MaxLineLength} characters.");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(line.Text))
                    continue;

                var parsed = HelperProtocol.Parse(line.Text!);
                if (parsed.Command is null)
                {
                    if (parsed.Id is long id)
                        writer.Failure(id, parsed.Code!, parsed.Message!);
                    else
                        ProtocolError(parsed.Code!, parsed.Message!);
                    continue;
                }

                if (await ExecuteAsync(parsed.Command))
                    break;
            }
        }
        finally
        {
            peripheral.Changed -= OnPeripheralChanged;
            await commands.WaitAsync();
            try
            {
                await EndSessionAsync("shutdown");
                await peripheral.StopAdvertisingAsync();
            }
            finally
            {
                commands.Release();
            }
        }

        return HelperExit.Success;
    }

    private async Task<bool> ExecuteAsync(HelperCommand command)
    {
        await commands.WaitAsync();
        try
        {
            switch (command.Name)
            {
                case "status":
                {
                    var devices = await peripheral.GetDevicesAsync();
                    writer.Success(command.Id, json =>
                    {
                        WriteAdapter(json);
                        WriteState(json);
                        WriteDevices(json, devices);
                    });
                    break;
                }
                case "devices.list":
                {
                    var devices = await peripheral.GetDevicesAsync();
                    writer.Success(command.Id, json => WriteDevices(json, devices));
                    break;
                }
                case "device.select":
                {
                    if (peripheral.CaptureActive && !string.Equals(peripheral.SelectedId, command.DeviceId, StringComparison.OrdinalIgnoreCase))
                        throw new HelperCommandException("SessionActive", "Stop the session before selecting another device.");
                    var device = await peripheral.SelectAsync(command.DeviceId!);
                    writer.Success(command.Id, json => WriteDevice(json, "device", device));
                    PublishState("selection");
                    break;
                }
                case "device.unpair":
                {
                    if (string.Equals(peripheral.SelectedId, command.DeviceId, StringComparison.OrdinalIgnoreCase))
                        await EndSessionAsync("unpaired");
                    await peripheral.UnpairAsync(command.DeviceId!);
                    writer.Success(command.Id);
                    PublishState("unpaired");
                    break;
                }
                case "advertising.start":
                    await peripheral.StartAdvertisingAsync(command.Discoverable);
                    writer.Success(command.Id, WriteState);
                    break;
                case "advertising.stop":
                    await EndSessionAsync("advertisingStopped");
                    await peripheral.StopAdvertisingAsync();
                    writer.Success(command.Id, WriteState);
                    break;
                case "pairing.start":
                    await peripheral.StartPairingAsync();
                    writer.Success(command.Id, WriteState);
                    break;
                case "pairing.stop":
                    await peripheral.StopPairingAsync();
                    writer.Success(command.Id);
                    break;
                case "session.start":
                {
                    bool changed = !peripheral.CaptureActive;
                    var device = await peripheral.StartCaptureAsync();
                    writer.Success(command.Id, json =>
                    {
                        WriteState(json);
                        WriteDevice(json, "device", device);
                    });
                    if (changed)
                        PublishState("sessionStarted");
                    break;
                }
                case "session.stop":
                    await EndSessionAsync("sessionStopped");
                    writer.Success(command.Id, WriteState);
                    break;
                case "key.test":
                    await peripheral.SendTestKeyAsync();
                    writer.Success(command.Id);
                    break;
                case "shutdown":
                    await EndSessionAsync("shutdown");
                    await peripheral.StopAdvertisingAsync();
                    writer.Success(command.Id);
                    return true;
                default:
                    writer.Failure(command.Id, "UnknownCommand", "The helper does not support this command.");
                    break;
            }
        }
        catch (HelperCommandException error)
        {
            writer.Failure(command.Id, error.Code, error.Message);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"{command.Name} failed: {error.Message} (HRESULT 0x{error.HResult:X8})");
            writer.Failure(command.Id, "Internal", $"{error.Message} (HRESULT 0x{error.HResult:X8})");
        }
        finally
        {
            commands.Release();
        }

        return false;
    }

    // Callers hold the command lock.
    private async Task EndSessionAsync(string reason)
    {
        bool wasActive = peripheral.CaptureActive;
        await peripheral.StopCaptureAsync(reason);
        if (wasActive && reason != "sessionStopped")
            PublishState(reason);
    }

    private void OnPeripheralChanged(string reason) => PublishState(reason);

    private async Task WatchParentAsync(int pid, TaskCompletionSource stopped)
    {
        try
        {
            using var parent = Process.GetProcessById(pid);
            await parent.WaitForExitAsync();
        }
        catch (ArgumentException)
        {
            // The parent already exited before the watch started.
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Parent watch failed: {error.Message}");
            return;
        }
        peripheral.RequestStopCapture("parent process exited");
        stopped.TrySetResult();
    }

    private void ProtocolError(string code, string message) => writer.Event("protocolError", json =>
    {
        json.WriteString("code", code);
        json.WriteString("message", message);
    });

    private void PublishState(string reason) => writer.Event("state", json =>
    {
        json.WriteString("reason", reason);
        WriteState(json);
    });

    private void WriteState(Utf8JsonWriter json)
    {
        json.WriteString("advertising", peripheral.AdvertisementStatus.ToString());
        json.WriteBoolean("discoverable", peripheral.Discoverable);
        if (peripheral.SelectedId is { } id)
            json.WriteString("selectedDeviceId", id);
        else
            json.WriteNull("selectedDeviceId");
        json.WriteString("session", peripheral.CaptureActive ? "active" : "idle");
    }

    private void WriteAdapter(Utf8JsonWriter json)
    {
        json.WriteStartObject("adapter");
        json.WriteString("name", adapter.Name);
        json.WriteString("radio", adapter.Radio);
        json.WriteBoolean("lowEnergy", adapter.LowEnergy);
        json.WriteBoolean("peripheralRole", adapter.PeripheralRole);
        json.WriteEndObject();
    }

    private static void WriteDevices(Utf8JsonWriter json, IReadOnlyList<KeyboardDevice> devices)
    {
        json.WriteStartArray("devices");
        foreach (var device in devices)
            WriteDevice(json, null, device);
        json.WriteEndArray();
    }

    private static void WriteDevice(Utf8JsonWriter json, string? property, KeyboardDevice device)
    {
        if (property is null)
            json.WriteStartObject();
        else
            json.WriteStartObject(property);
        json.WriteString("id", device.Id);
        json.WriteString("name", device.Name);
        json.WriteBoolean("paired", device.Paired);
        json.WriteString("protection", device.Protection);
        json.WriteBoolean("connected", device.Connected);
        json.WriteBoolean("reportSubscribed", device.ReportSubscribed);
        json.WriteBoolean("bootSubscribed", device.BootSubscribed);
        json.WriteString("protocol", device.Protocol);
        json.WriteBoolean("suspended", device.Suspended);
        json.WriteString("readiness", device.Readiness);
        json.WriteBoolean("selected", device.Selected);
        json.WriteEndObject();
    }
}

/// <summary>Process exit codes the Node runtime maps to typed errors.</summary>
internal static class HelperExit
{
    internal const int Success = 0;
    internal const int ProviderFailed = 1;
    internal const int Usage = 2;
    internal const int ProviderBusy = 3;
    internal const int AdapterUnavailable = 4;
}
