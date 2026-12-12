using System.Text.Json;

namespace VrInputRelay.Core;

/// <summary>
/// A failure as the CLI explains it: a stable code, what went wrong, and steps the user can take.
/// </summary>
public sealed record Problem(string Code, string Message, IReadOnlyList<string> Guidance)
{
    /// <summary>Creates a problem with no steps.</summary>
    public Problem(string code, string message) : this(code, message, [])
    {
    }

    /// <summary>Reads a <c>{code, message, guidance?}</c> object.</summary>
    public static Problem Parse(JsonElement element)
    {
        var guidance = new List<string>();
        if (element.TryGetProperty("guidance", out var steps) && steps.ValueKind == JsonValueKind.Array)
        {
            foreach (var step in steps.EnumerateArray())
            {
                if (step.ValueKind == JsonValueKind.String)
                    guidance.Add(step.GetString()!);
            }
        }

        return new Problem(
            Json.String(element, "code") ?? "Unknown",
            Json.String(element, "message") ?? "Something went wrong.",
            guidance);
    }
}

/// <summary>The default Bluetooth adapter as the helper sees it.</summary>
public sealed record AdapterInfo(string Name, string Radio, bool LowEnergy, bool PeripheralRole)
{
    /// <summary>Whether the radio is on and can act as a Bluetooth LE keyboard.</summary>
    public bool IsUsable => Radio == "On" && LowEnergy && PeripheralRole;

    /// <summary>Reads an adapter object.</summary>
    public static AdapterInfo Parse(JsonElement element) => new(
        Json.String(element, "name") ?? "Bluetooth adapter",
        Json.String(element, "radio") ?? "Unknown",
        Json.Bool(element, "lowEnergy"),
        Json.Bool(element, "peripheralRole"));
}

/// <summary>A paired or subscribed Bluetooth host, such as a Quest headset.</summary>
public sealed record DeviceInfo(string Id, string Name, string Readiness, bool Connected, bool Selected)
{
    /// <summary>Whether the device can receive keyboard input now.</summary>
    public bool IsReady => Readiness == "ready";

    /// <summary>Reads a device object.</summary>
    public static DeviceInfo Parse(JsonElement element) => new(
        Json.String(element, "id") ?? "",
        Json.String(element, "name") ?? "Unknown device",
        Json.String(element, "readiness") ?? "unresolved",
        Json.Bool(element, "connected"),
        Json.Bool(element, "selected"));

    /// <summary>Reads a <c>devices</c> array, if present.</summary>
    public static IReadOnlyList<DeviceInfo> ParseList(JsonElement element, string property = "devices")
    {
        var devices = new List<DeviceInfo>();
        if (element.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var device in list.EnumerateArray())
                devices.Add(Parse(device));
        }
        return devices;
    }
}

/// <summary>Advertising, selection, and session state, from state events and several command results.</summary>
public sealed record ServiceState(string Advertising, bool Discoverable, string? SelectedDeviceId, bool SessionActive)
{
    /// <summary>Reads the state fields of an event or result.</summary>
    public static ServiceState Parse(JsonElement element) => new(
        Json.String(element, "advertising") ?? "Unknown",
        Json.Bool(element, "discoverable"),
        Json.String(element, "selectedDeviceId"),
        Json.String(element, "session") == "active");

    /// <summary>Whether the element carries state fields.</summary>
    public static bool IsPresent(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("session", out _);
}

/// <summary>The result of the <c>status</c> command.</summary>
public sealed record ServiceStatus(ServiceState State, AdapterInfo Adapter, IReadOnlyList<DeviceInfo> Devices)
{
    /// <summary>Reads a <c>status</c> result.</summary>
    public static ServiceStatus Parse(JsonElement element) => new(
        ServiceState.Parse(element),
        element.TryGetProperty("adapter", out var adapter)
            ? AdapterInfo.Parse(adapter)
            : new AdapterInfo("Bluetooth adapter", "Unknown", false, false),
        DeviceInfo.ParseList(element));
}

/// <summary>An event written by <c>serve --json</c>.</summary>
public abstract record ServiceEvent
{
    /// <summary>Reads an event line. Unknown events become <see cref="UnknownEvent"/>.</summary>
    public static ServiceEvent Parse(JsonElement element)
    {
        var name = Json.String(element, "event") ?? "";
        return name switch
        {
            "ready" => new ReadyEvent(Json.Int(element, "protocol"), Json.String(element, "version") ?? "unknown"),
            "started" => new HelperStartedEvent(
                element.TryGetProperty("adapter", out var adapter)
                    ? AdapterInfo.Parse(adapter)
                    : new AdapterInfo("Bluetooth adapter", "Unknown", false, false),
                Json.Int(element, "pid")),
            "stopped" => new HelperStoppedEvent(
                Json.String(element, "reason") == "requested",
                element.TryGetProperty("error", out var error) ? Problem.Parse(error) : null),
            "state" => new StateChangedEvent(ServiceState.Parse(element), Json.String(element, "reason") ?? ""),
            "selectionNotRestored" => new SelectionNotRestoredEvent(
                Json.String(element, "deviceId") ?? "",
                Json.String(element, "message") ?? ""),
            "error" => new ServiceErrorEvent(element.TryGetProperty("error", out var problem)
                ? Problem.Parse(problem)
                : new Problem("Unknown", "The service reported an error.")),
            "protocolError" or "helperProtocolError" => new ProtocolErrorEvent(
                name,
                Json.String(element, "code") ?? "Unknown",
                Json.String(element, "message") ?? ""),
            _ => new UnknownEvent(name)
        };
    }
}

/// <summary>The service is reading commands.</summary>
public sealed record ReadyEvent(int Protocol, string Version) : ServiceEvent;

/// <summary>The native helper started.</summary>
public sealed record HelperStartedEvent(AdapterInfo Adapter, int Pid) : ServiceEvent;

/// <summary>The native helper stopped, on request or because it exited. The next command starts it again.</summary>
public sealed record HelperStoppedEvent(bool Requested, Problem? Error) : ServiceEvent;

/// <summary>Advertising, subscriptions, selection, or the session changed.</summary>
public sealed record StateChangedEvent(ServiceState State, string Reason) : ServiceEvent;

/// <summary>The saved headset could not be selected when the helper started.</summary>
public sealed record SelectionNotRestoredEvent(string DeviceId, string Message) : ServiceEvent;

/// <summary>The service could not start the helper on its own.</summary>
public sealed record ServiceErrorEvent(Problem Problem) : ServiceEvent;

/// <summary>A command line or helper line was rejected.</summary>
public sealed record ProtocolErrorEvent(string Source, string Code, string Message) : ServiceEvent;

/// <summary>An event this app does not know.</summary>
public sealed record UnknownEvent(string Name) : ServiceEvent;

internal static class Json
{
    public static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static bool Bool(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.True;

    public static int Int(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number)
            ? number
            : 0;
}
