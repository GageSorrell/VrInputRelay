using System.Text;

const string usage = "Usage: KeyboardPrototype [--check-adapter | --service [--parent-pid <pid>]]";

if (args is ["--service", ..])
{
    if (!TryParseServiceArgs(args[1..], out int? parentPid))
    {
        Console.Error.WriteLine(usage);
        return HelperExit.Usage;
    }
    return await RunServiceAsync(parentPid);
}

try
{
    if (args.Length > 0 && args is not ["--check-adapter"])
    {
        Console.Error.WriteLine(usage);
        return HelperExit.Usage;
    }

    var adapter = await BluetoothAdapterCheck.ReadAsync();
    Console.WriteLine($"Default Bluetooth adapter: {adapter.Name}");
    Console.WriteLine($"Radio: {adapter.Radio}");
    Console.WriteLine($"Bluetooth LE: {adapter.LowEnergy}");
    Console.WriteLine($"LE peripheral role: {adapter.PeripheralRole}");
    if (adapter.Problem is { } problem)
        throw new InvalidOperationException(problem);
    if (args is ["--check-adapter"])
        return HelperExit.Success;

    using var provider = ProviderLock.TryAcquire()
        ?? throw new InvalidOperationException("Another QuestInputForwarder provider is already running.");
    await KeyboardConsole.RunAsync();
    return HelperExit.Success;
}
catch (Exception error)
{
    Console.Error.WriteLine($"{error.Message} (HRESULT 0x{error.HResult:X8})");
    return HelperExit.ProviderFailed;
}

static async Task<int> RunServiceAsync(int? parentPid)
{
    // Protocol messages own stdout. Anything else written through Console.Out becomes a stderr diagnostic.
    var protocolOutput = Console.OpenStandardOutput();
    Console.SetOut(Console.Error);
    var writer = new ProtocolWriter(protocolOutput);
    using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));

    try
    {
        using var provider = ProviderLock.TryAcquire();
        if (provider is null)
        {
            HelperService.Fatal(writer, "ProviderBusy", "Another QuestInputForwarder provider is already running.");
            return HelperExit.ProviderBusy;
        }

        AdapterInfo adapter;
        try
        {
            adapter = await BluetoothAdapterCheck.ReadAsync();
        }
        catch (Exception error)
        {
            HelperService.Fatal(writer, "AdapterUnavailable", error.Message);
            return HelperExit.AdapterUnavailable;
        }
        if (adapter.Problem is { } problem)
        {
            HelperService.Fatal(writer, "AdapterUnavailable", problem);
            return HelperExit.AdapterUnavailable;
        }

        return await HelperService.RunAsync(writer, adapter, input, parentPid);
    }
    catch (Exception error)
    {
        HelperService.Fatal(writer, "ProviderFailed", $"{error.Message} (HRESULT 0x{error.HResult:X8})");
        return HelperExit.ProviderFailed;
    }
}

static bool TryParseServiceArgs(string[] rest, out int? parentPid)
{
    parentPid = null;
    switch (rest)
    {
        case []:
            return true;
        case ["--parent-pid", var value] when int.TryParse(value, out int pid) && pid > 0:
            parentPid = pid;
            return true;
        default:
            return false;
    }
}
