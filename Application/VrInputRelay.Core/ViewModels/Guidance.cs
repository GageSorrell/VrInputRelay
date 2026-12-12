namespace VrInputRelay.Core.ViewModels;

/// <summary>What a status means and how to fix it, worded for the desktop app.</summary>
public sealed record StatusText(string Title, string Detail, IReadOnlyList<string> Steps);

/// <summary>Plain-language explanations of adapter and headset states.</summary>
public static class Guidance
{
    private static readonly string[] RadioSteps =
    [
        "Turn Bluetooth on in Settings > Bluetooth & devices.",
        "If it is already on, turn it off and on again."
    ];

    private static readonly string[] ReconnectSteps =
    [
        "Wake the headset. It reconnects to a paired keyboard on its own.",
        "If it does not reconnect within a minute, open Settings > Devices > Bluetooth on the headset and select this PC."
    ];

    private static readonly string[] RepairSteps =
    [
        "Forget this PC on the headset, then select Pair a headset to pair it again."
    ];

    /// <summary>The steps shown while waiting for a headset to pair.</summary>
    public static IReadOnlyList<string> PairingSteps(string pcName) =>
    [
        "On the headset, open Settings > Devices > Bluetooth and choose Pair new device.",
        "Compare the code in the VR Input Relay dialog with the headset’s code and select Pair on both devices.",
        $"If the keyboard does not connect after pairing, select the saved {pcName} entry on the headset.",
        "If pairing stalls, select Reset Bluetooth and pair, then reopen Pair new device on the headset."
    ];

    /// <summary>The adapter's state, and what to do if it cannot act as a keyboard.</summary>
    public static StatusText Adapter(AdapterInfo adapter, string advertising, bool discoverable)
    {
        if (adapter.Radio != "On")
        {
            return new StatusText(
                $"Bluetooth is {adapter.Radio.ToLowerInvariant()}",
                $"{adapter.Name} must be on to act as a keyboard.",
                RadioSteps);
        }
        if (!adapter.LowEnergy)
        {
            return new StatusText(
                "Bluetooth LE is not supported",
                $"{adapter.Name} does not support Bluetooth Low Energy.",
                ["Use a Bluetooth 4.0 or newer adapter, such as a USB Bluetooth 5 dongle."]);
        }
        if (!adapter.PeripheralRole)
        {
            return new StatusText(
                "This adapter cannot act as a keyboard",
                $"{adapter.Name} cannot act as a Bluetooth LE peripheral.",
                [
                    "Update the Bluetooth driver from the adapter or PC maker.",
                    "If that does not help, use an adapter that supports the LE peripheral role."
                ]);
        }

        string visibility = advertising == "Started"
            ? discoverable ? "Visible to headsets" : "Available to paired headsets"
            : "Not advertising yet";
        return new StatusText("Bluetooth is on", $"{adapter.Name} · {visibility}", []);
    }

    /// <summary>A short label for a device list entry.</summary>
    public static string ReadinessLabel(string readiness) => readiness switch
    {
        "ready" => "Ready",
        "notEncrypted" => "Pairing not finished",
        "disconnected" => "Not connected",
        "notificationFailed" => "Reconnecting",
        "suspended" => "Asleep",
        "noSubscription" => "Waiting for the headset",
        "unresolved" => "Not found",
        _ => readiness
    };

    /// <summary>What a device's readiness means and how to make it ready. Null when ready.</summary>
    public static StatusText? Readiness(string name, string readiness) => readiness switch
    {
        "ready" => null,
        "notEncrypted" => new StatusText(
            $"{name} has not finished pairing",
            "The headset is not paired with encryption yet.",
            [
                "Compare the Windows pairing code with the code on the headset, then select Pair on both.",
                "If pairing stalls after confirming the code, turn Bluetooth off and on in Windows, then pair again.",
                .. RepairSteps
            ]),
        "disconnected" => new StatusText($"{name} is not connected", "The headset is paired but not connected.", ReconnectSteps),
        "notificationFailed" => new StatusText(
            $"{name} is reconnecting",
            "Sending to the headset failed; waiting for it to reconnect.",
            ReconnectSteps),
        "suspended" => new StatusText(
            $"{name} is asleep",
            "The headset has paused keyboard input, usually because it is asleep.",
            ["Wake the headset. Input resumes when it asks for keyboard reports again."]),
        "noSubscription" => new StatusText(
            $"Waiting for {name}",
            "The headset is paired but has not connected and subscribed to keyboard input.",
            [.. ReconnectSteps, .. RepairSteps]),
        "unresolved" => new StatusText(
            $"{name} cannot be found",
            "Windows cannot find the headset right now.",
            ["Wait for the headset to reconnect.", .. RepairSteps]),
        _ => new StatusText($"{name} is not ready", $"Readiness: {readiness}.", ReconnectSteps)
    };
}
