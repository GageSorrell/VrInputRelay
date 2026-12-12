internal enum KeyboardProtocol : byte
{
    Boot = 0,
    Report = 1,
}

internal enum KeyboardAttribute
{
    ProtocolMode,
    ControlPoint,
    Leds,
}

/// <summary>Readiness reasons shared with the Node runtime through the helper protocol.</summary>
internal static class KeyboardReadiness
{
    internal const string Ready = "ready";
    internal const string NotEncrypted = "notEncrypted";
    internal const string Disconnected = "disconnected";
    internal const string NotificationFailed = "notificationFailed";
    internal const string Suspended = "suspended";
    internal const string NoSubscription = "noSubscription";
    internal const string Unresolved = "unresolved";
}

internal sealed class KeyboardSession
{
    internal const byte InvalidOffset = 0x07;
    internal const byte InvalidLength = 0x0D;
    internal const byte ValueNotAllowed = 0x13;

    internal SemaphoreSlim Operations { get; } = new(1);
    internal KeyboardProtocol Protocol { get; private set; } = KeyboardProtocol.Report;
    internal bool Suspended { get; private set; }
    internal byte Leds { get; private set; }
    internal byte[] InputReport { get; set; } = KeyboardReport.Released;
    internal bool NotificationFailed { get; set; }

    internal byte? Write(KeyboardAttribute attribute, uint offset, ReadOnlySpan<byte> value)
    {
        if (offset != 0)
            return InvalidOffset;
        if (value.Length != 1)
            return InvalidLength;

        switch (attribute)
        {
            case KeyboardAttribute.ProtocolMode when value[0] <= (byte)KeyboardProtocol.Report:
                Protocol = (KeyboardProtocol)value[0];
                break;
            case KeyboardAttribute.ControlPoint when value[0] <= 1:
                Suspended = value[0] == 0;
                break;
            case KeyboardAttribute.Leds:
                Leds = (byte)(value[0] & 0x1F);
                break;
            default:
                return ValueNotAllowed;
        }

        return null;
    }

    internal KeyboardProtocol? ReadyProtocol(bool encryptedBond, bool connected, bool reportSubscribed, bool bootSubscribed) =>
        Readiness(encryptedBond, connected, reportSubscribed, bootSubscribed) == KeyboardReadiness.Ready ? Protocol : null;

    /// <summary>Explains why input cannot be delivered, in the order an operator would fix it.</summary>
    internal string Readiness(bool encryptedBond, bool connected, bool reportSubscribed, bool bootSubscribed)
    {
        if (!encryptedBond)
            return KeyboardReadiness.NotEncrypted;
        if (!connected)
            return KeyboardReadiness.Disconnected;
        if (NotificationFailed)
            return KeyboardReadiness.NotificationFailed;
        if (Suspended)
            return KeyboardReadiness.Suspended;
        bool subscribed = Protocol == KeyboardProtocol.Boot ? bootSubscribed : reportSubscribed;
        return subscribed ? KeyboardReadiness.Ready : KeyboardReadiness.NoSubscription;
    }

    internal static T? FindSubscriber<T>(IEnumerable<T> subscribers, string selectedId, Func<T, string> deviceId)
        where T : class =>
        subscribers.FirstOrDefault(subscriber => string.Equals(deviceId(subscriber), selectedId, StringComparison.OrdinalIgnoreCase));
}
