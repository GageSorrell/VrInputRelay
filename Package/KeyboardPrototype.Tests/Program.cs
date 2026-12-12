var quest = new KeyboardSession();
var secondHost = new KeyboardSession();

Equal(KeyboardProtocol.Report, quest.ReadyProtocol(true, true, true, false), "Default to Report mode");
Equal(null, quest.ReadyProtocol(true, true, false, true), "Boot subscription cannot receive Report input");
Equal(null, quest.ReadyProtocol(false, true, true, true), "Unencrypted bond cannot receive input");
Equal(null, quest.ReadyProtocol(true, false, true, true), "Disconnected bond with cached subscriptions cannot receive input");
Equal(null, quest.ReadyProtocol(true, true, false, false), "Connected bond alone cannot receive input");

Equal(null, quest.Write(KeyboardAttribute.ProtocolMode, 0, [0]), "Set Boot mode");
Equal(KeyboardProtocol.Boot, quest.ReadyProtocol(true, true, true, true), "Use Boot when both subscriptions exist");
Equal(null, quest.ReadyProtocol(true, true, true, false), "Do not fall back to Report without a Boot subscription");
Equal(KeyboardProtocol.Report, secondHost.ReadyProtocol(true, true, true, false), "Second host retains its own protocol");

Equal(null, quest.Write(KeyboardAttribute.Leds, 0, [0xFF]), "Write LEDs");
Equal((byte)0x1F, quest.Leds, "LED report keeps only the five defined bits");
Equal((byte)0, secondHost.Leds, "LED write is isolated to its host");
Equal(KeyboardSession.InvalidOffset, quest.Write(KeyboardAttribute.Leds, 1, [0]), "Reject LED write at nonzero offset");
Equal(KeyboardSession.InvalidLength, quest.Write(KeyboardAttribute.Leds, 0, [0, 0]), "Reject multi-byte LED write");
Equal((byte)0x1F, quest.Leds, "Invalid writes preserve current LEDs");
Equal(KeyboardSession.ValueNotAllowed, quest.Write(KeyboardAttribute.ProtocolMode, 0, [2]), "Reject unsupported mode");
Equal(KeyboardProtocol.Boot, quest.Protocol, "Invalid mode write preserves Boot");

Equal(null, quest.Write(KeyboardAttribute.ControlPoint, 0, [0]), "Suspend");
Equal(null, quest.ReadyProtocol(true, true, true, true), "Suspend stops input for that host");
Equal(KeyboardProtocol.Report, secondHost.ReadyProtocol(true, true, true, false), "Suspend does not alter another host");
Equal(null, quest.Write(KeyboardAttribute.ControlPoint, 0, [1]), "Exit suspend");
Equal(KeyboardProtocol.Boot, quest.ReadyProtocol(true, true, false, true), "Resume Boot input");
Equal(null, quest.Write(KeyboardAttribute.ProtocolMode, 0, [1]), "Switch back to Report");
Equal(KeyboardProtocol.Report, quest.ReadyProtocol(true, true, true, true), "Resume Report input");
quest.NotificationFailed = true;
Equal(null, quest.ReadyProtocol(true, true, true, true), "Notification failure invalidates cached readiness");
Equal(KeyboardProtocol.Report, secondHost.ReadyProtocol(true, true, true, false), "Notification failure is isolated to one host");

var reconnected = new KeyboardSession();
Equal(null, reconnected.ReadyProtocol(true, true, false, false), "Reconnect waits for a usable subscription");
Equal(KeyboardProtocol.Report, reconnected.ReadyProtocol(true, true, true, false), "Reconnect starts in Report mode");
Equal((byte)0, reconnected.Leds, "Reconnect starts with LEDs off");
EqualReport([0, 0, 0, 0, 0, 0, 0, 0], reconnected.InputReport, "Reconnect starts with no key down");

var selected = new Subscriber("Quest-id");
var other = new Subscriber("Other-id");
Equal(selected, KeyboardSession.FindSubscriber([other, selected], "quest-id", host => host.Id),
    "Find the selected subscriber regardless of order or ID casing");
Equal(null, KeyboardSession.FindSubscriber([other], selected.Id, host => host.Id),
    "A remaining subscriber cannot take over a disconnected selection");
var reconnectedSubscriber = new Subscriber(selected.Id);
Equal(reconnectedSubscriber, KeyboardSession.FindSubscriber([reconnectedSubscriber, other], selected.Id, host => host.Id),
    "A reconnect resolves the new subscription for the same bonded identity");

Equal((byte)0xE0, KeyboardReport.Usage(0x1D, false, 0xA2), "Left Control");
Equal((byte)0xE4, KeyboardReport.Usage(0x1D, true, 0xA3), "Right Control");
Equal((byte)0xE6, KeyboardReport.Usage(0x38, true, 0xA5), "Right Alt");
Equal((byte)0x28, KeyboardReport.Usage(0x1C, false, 0x0D), "Main Enter");
Equal((byte)0x58, KeyboardReport.Usage(0x1C, true, 0x0D), "Keypad Enter");
Equal((byte)0x5F, KeyboardReport.Usage(0x47, false, 0x24), "Keypad 7 with Num Lock off");
Equal((byte)0x4A, KeyboardReport.Usage(0x47, true, 0x24), "Dedicated Home");
Equal((byte)0x60, KeyboardReport.Usage(0x48, false, 0x26), "Keypad 8 with Num Lock off");
Equal((byte)0x52, KeyboardReport.Usage(0x48, true, 0x26), "Dedicated Up");
Equal((byte)0x45, KeyboardReport.Usage(0x58, false, 0x7B), "F12");
Equal((byte)0x73, KeyboardReport.Usage(0x76, false, 0x87), "F24");
Equal((byte)0x46, KeyboardReport.Usage(0x37, true, 0x2C), "Print Screen");
Equal((byte)0x48, KeyboardReport.Usage(0x45, false, 0x13), "Pause");
Equal((byte)0, KeyboardReport.Usage(0x2A, true, 0x10), "Ignore the fake extended Shift scan code");

var keyboard = new KeyboardReport();
EqualReport([0x10, 0, 0, 0, 0, 0, 0, 0], keyboard.Update(0xE4, true), "Right Control down");
EqualReport([0x12, 0, 0, 0, 0, 0, 0, 0], keyboard.Update(0xE1, true), "Control and Shift");
EqualReport([0x12, 0, 0x04, 0, 0, 0, 0, 0], keyboard.Update(0x04, true), "Control+Shift+A");
Equal(null, keyboard.Update(0x04, true), "Windows typematic does not produce duplicate reports");
EqualReport([0x12, 0, 0, 0, 0, 0, 0, 0], keyboard.Update(0x04, false), "Release A while holding modifiers");
EqualReport([0x10, 0, 0, 0, 0, 0, 0, 0], keyboard.Update(0xE1, false), "Release only Shift");
EqualReport([0, 0, 0, 0, 0, 0, 0, 0], keyboard.Update(0xE4, false), "Release final modifier");

foreach (byte usage in new byte[] { 4, 5, 6, 7, 8 })
    keyboard.Update(usage, true);
EqualReport([0, 0, 4, 5, 6, 7, 8, 9], keyboard.Update(9, true), "Six simultaneous keys");
EqualReport([0, 0, 1, 1, 1, 1, 1, 1], keyboard.Update(10, true), "Seventh key reports ErrorRollOver");
EqualReport([0x40, 0, 1, 1, 1, 1, 1, 1], keyboard.Update(0xE6, true), "Rollover preserves modifiers");
EqualReport([0x40, 0, 4, 5, 7, 8, 9, 10], keyboard.Update(6, false), "Release during rollover recovers exact keys");
Equal(false, keyboard.IsStopChord(KeyboardReport.EscapeShortcutKey, true), "Alt+F12 alone is not the stop shortcut");
keyboard.Update(0xE0, true);
Equal(true, keyboard.IsStopChord(KeyboardReport.EscapeShortcutKey, true), "Ctrl+Alt+F12 stops even during rollover");
Equal(false, keyboard.IsStopChord(KeyboardReport.EscapeShortcutKey, false), "F12 release does not retrigger stop");
Equal(true, new KeyboardReport().IsStopChord(KeyboardReport.EscapeShortcutKey, true, true, true),
    "The shortcut works with modifiers held before activation");

var forwarded = new List<byte[]>();
var idle = new KeyboardReport();
idle.Forward(0xE0, true, forwarded.Add);
idle.Forward(0xE6, true, forwarded.Add);
Equal(true, idle.IsStopChord(KeyboardReport.EscapeShortcutKey, true), "Detect the buffered emergency chord");
Equal(0, forwarded.Count, "No idle emergency prefix is sent to the host");
idle.Forward(0x4C, true, forwarded.Add);
Equal(1, forwarded.Count, "An ordinary Ctrl+Alt chord is sent with its modifier bits");
EqualReport([0x41, 0, 0x4C, 0, 0, 0, 0, 0], forwarded[0], "Ctrl+Right Alt+Delete report");
forwarded.Clear();
var tap = new KeyboardReport();
tap.Forward(0xE2, true, forwarded.Add);
tap.Forward(0xE2, false, forwarded.Add);
Equal(2, forwarded.Count, "A standalone Alt tap still forwards");
EqualReport([4, 0, 0, 0, 0, 0, 0, 0], forwarded[0], "Alt tap down");
EqualReport([0, 0, 0, 0, 0, 0, 0, 0], forwarded[1], "Alt tap up");
Console.WriteLine("Keyboard session and capture report checks passed.");
await HelperProtocolChecks.RunAsync();

static void Equal<T>(T expected, T actual, string scenario)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{scenario}. Expected {expected}, got {actual}.");
}

static void EqualReport(byte[] expected, byte[]? actual, string scenario)
{
    if (actual is null || !expected.AsSpan().SequenceEqual(actual))
        throw new InvalidOperationException($"{scenario}. Unexpected report bytes.");
}

sealed class Subscriber(string id)
{
    internal string Id { get; } = id;
}
