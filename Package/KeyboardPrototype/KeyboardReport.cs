internal sealed class KeyboardReport
{
    internal static readonly byte[] Released = new byte[8];
    internal const byte EscapeShortcutKey = 0x45; // F12
    internal const byte Pause = 0x48;
    private readonly List<byte> keys = new(7);
    private byte modifiers;
    private byte[]? pendingModifiers;

    internal bool IsStopChord(byte usage, bool down, bool localControl = false, bool localAlt = false) =>
        usage == EscapeShortcutKey && down &&
        (localControl || (modifiers & 0x11) != 0) && (localAlt || (modifiers & 0x44) != 0);

    internal void Forward(byte usage, bool down, Action<byte[]> send)
    {
        var report = Update(usage, down);
        if (report is null)
            return;

        bool modifier = usage is >= 0xE0 and <= 0xE7;
        bool emergencyPrefix = usage is 0xE0 or 0xE2 or 0xE4 or 0xE6;
        // Wait to see whether an idle Ctrl/Alt press becomes the local stop shortcut.
        if (down && modifier && keys.Count == 0 && (emergencyPrefix || pendingModifiers is not null))
        {
            pendingModifiers = report;
            return;
        }

        var pending = pendingModifiers;
        pendingModifiers = null;
        if (pending is not null && modifier && !down)
            send(pending); // Preserve a modifier tap or a chord made up of modifiers alone.
        send(report); // Ordinary chords include the buffered modifier bits in their key report.
    }

    internal byte[]? Update(byte usage, bool down)
    {
        if (usage == 0)
            return null;
        if (usage is >= 0xE0 and <= 0xE7)
        {
            int bit = 1 << (usage - 0xE0);
            byte next = (byte)(down ? modifiers | bit : modifiers & ~bit);
            if (next == modifiers)
                return null;
            modifiers = next;
        }
        else if (down)
        {
            if (keys.Contains(usage))
                return null;
            keys.Add(usage);
        }
        else if (!keys.Remove(usage))
        {
            return null;
        }

        var report = new byte[8];
        report[0] = modifiers;
        if (keys.Count > 6)
            report.AsSpan(2).Fill(0x01); // ErrorRollOver applies to every key slot.
        else
            keys.CopyTo(report, 2);
        return report;
    }

    internal static byte Usage(uint scanCode, bool extended, uint virtualKey)
    {
        // Pause, Print Screen, and Num Lock are special multi-byte scan sequences.
        if (virtualKey is 0x13 or 0x03)
            return Pause;
        if (virtualKey == 0x2C)
            return 0x46;
        if (virtualKey == 0x90)
            return 0x53;
        if (virtualKey is >= 0x7C and <= 0x87) // F13–F24
            return (byte)(0x68 + virtualKey - 0x7C);

        if (extended)
            return scanCode switch
            {
                0x1C => 0x58, 0x1D => 0xE4, 0x35 => 0x54, 0x37 => 0x46, 0x38 => 0xE6,
                0x47 => 0x4A, 0x48 => 0x52, 0x49 => 0x4B, 0x4B => 0x50, 0x4D => 0x4F,
                0x4F => 0x4D, 0x50 => 0x51, 0x51 => 0x4E, 0x52 => 0x49, 0x53 => 0x4C,
                0x5B => 0xE3, 0x5C => 0xE7, 0x5D => 0x65,
                _ => 0,
            };

        return scanCode switch
        {
            0x01 => 0x29,
            >= 0x02 and <= 0x0B => (byte)(0x1E + scanCode - 2),
            0x0C => 0x2D, 0x0D => 0x2E, 0x0E => 0x2A, 0x0F => 0x2B,
            0x10 => 0x14, 0x11 => 0x1A, 0x12 => 0x08, 0x13 => 0x15, 0x14 => 0x17,
            0x15 => 0x1C, 0x16 => 0x18, 0x17 => 0x0C, 0x18 => 0x12, 0x19 => 0x13,
            0x1A => 0x2F, 0x1B => 0x30, 0x1C => 0x28, 0x1D => 0xE0,
            0x1E => 0x04, 0x1F => 0x16, 0x20 => 0x07, 0x21 => 0x09, 0x22 => 0x0A,
            0x23 => 0x0B, 0x24 => 0x0D, 0x25 => 0x0E, 0x26 => 0x0F,
            0x27 => 0x33, 0x28 => 0x34, 0x29 => 0x35, 0x2A => 0xE1, 0x2B => 0x31,
            0x2C => 0x1D, 0x2D => 0x1B, 0x2E => 0x06, 0x2F => 0x19,
            0x30 => 0x05, 0x31 => 0x11, 0x32 => 0x10, 0x33 => 0x36, 0x34 => 0x37,
            0x35 => 0x38, 0x36 => 0xE5, 0x37 => 0x55, 0x38 => 0xE2, 0x39 => 0x2C, 0x3A => 0x39,
            >= 0x3B and <= 0x44 => (byte)(0x3A + scanCode - 0x3B),
            0x45 => 0x53, 0x46 => 0x47,
            0x47 => 0x5F, 0x48 => 0x60, 0x49 => 0x61, 0x4A => 0x56,
            0x4B => 0x5C, 0x4C => 0x5D, 0x4D => 0x5E, 0x4E => 0x57,
            0x4F => 0x59, 0x50 => 0x5A, 0x51 => 0x5B, 0x52 => 0x62, 0x53 => 0x63,
            0x56 => 0x64, 0x57 => 0x44, 0x58 => EscapeShortcutKey,
            _ => 0,
        };
    }
}
