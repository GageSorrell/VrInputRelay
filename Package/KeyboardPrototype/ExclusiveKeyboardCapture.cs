using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32;

internal sealed class ExclusiveKeyboardCapture
{
    private const uint QuitMessage = 0x0012;
    private const uint Extended = 0x01;
    private const uint Injected = 0x12; // Includes LLKHF_LOWER_IL_INJECTED.
    private const uint KeyUp = 0x80;
    private readonly KeyboardReport keyboard = new();
    private readonly bool[] locallyPressed = new bool[256];
    private readonly Channel<byte[]> reports = Channel.CreateBounded<byte[]>(128);
    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? stopReason;
    private uint threadId;

    internal ChannelReader<byte[]> Reports => reports.Reader;
    internal string? StopReason => Volatile.Read(ref stopReason);
    internal Task Finished => finished.Task;

    internal async Task StartAsync()
    {
        new Thread(HookLoop) { IsBackground = true, Name = "Keyboard capture" }.Start();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch
        {
            Stop("could not start the Windows keyboard hook");
            throw;
        }
    }

    internal void Stop(string reason)
    {
        if (Interlocked.CompareExchange(ref stopReason, reason, null) is not null)
            return;

        // The callback passes keys through as soon as the reason is set, even before unhooking.
        uint owner = Volatile.Read(ref threadId);
        if (owner != 0)
            PostThreadMessage(owner, QuitMessage, 0, 0);
        reports.Writer.TryComplete();
    }

    private void HookLoop()
    {
        nint hook = 0;
        HookProc callback = OnKeyboard;
        try
        {
            PeekMessage(out _, 0, 0, 0, 0); // Create the thread's message queue before publishing its ID.
            Volatile.Write(ref threadId, GetCurrentThreadId());
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionEnding += OnSessionEnding;

            if (!IsOnInputDesktop())
                throw new InvalidOperationException("The Windows input desktop is unavailable.");
            for (int key = 0x08; key < locallyPressed.Length; key++)
                locallyPressed[key] = (GetAsyncKeyState(key) & 0x8000) != 0;

            hook = SetWindowsHookEx(13, callback, GetModuleHandle(null), 0); // WH_KEYBOARD_LL
            if (hook == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not install the Windows keyboard hook.");

            started.TrySetResult();
            while (StopReason is null)
            {
                int result = GetMessage(out var message, 0, 0, 0);
                if (result == 0)
                    break;
                if (result < 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "The keyboard message loop failed.");
                DispatchMessage(ref message);
            }
        }
        catch (Exception error)
        {
            started.TrySetException(error);
            Stop("Windows keyboard hook failed");
        }
        finally
        {
            if (hook != 0)
                UnhookWindowsHookEx(hook);
            GC.KeepAlive(callback);
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.SessionEnding -= OnSessionEnding;
            Volatile.Write(ref threadId, 0);
            Stop("Windows keyboard hook ended");
            finished.TrySetResult();
        }
    }

    private nint OnKeyboard(int code, nint message, nint data)
    {
        if (code != 0 || StopReason is not null)
            return CallNextHookEx(0, code, message, data);

        try
        {
            var key = Marshal.PtrToStructure<LowLevelKey>(data);
            if ((key.Flags & Injected) != 0)
                return CallNextHookEx(0, code, message, data);

            bool down = (key.Flags & KeyUp) == 0;
            byte usage = KeyboardReport.Usage(key.ScanCode, (key.Flags & Extended) != 0, key.VirtualKey);
            if (keyboard.IsStopChord(usage, down, locallyPressed[0xA2] || locallyPressed[0xA3],
                locallyPressed[0xA4] || locallyPressed[0xA5]))
            {
                Stop("emergency shortcut");
                return 1;
            }

            // Keys already down when capture started belong to Windows until their first release.
            if (key.VirtualKey < locallyPressed.Length && locallyPressed[key.VirtualKey])
            {
                if (!down)
                    locallyPressed[key.VirtualKey] = false;
                return CallNextHookEx(0, code, message, data);
            }

            keyboard.Forward(usage, down, Queue);
            // Pause can produce a make sequence without a break sequence.
            if (usage == KeyboardReport.Pause && down)
                keyboard.Forward(usage, false, Queue);
            if (StopReason is null)
                return 1;
        }
        catch
        {
            Stop("keyboard capture failed");
        }

        return CallNextHookEx(0, code, message, data);
    }

    private void Queue(byte[] report)
    {
        if (!reports.Writer.TryWrite(report))
            Stop("keyboard report queue stopped accepting input");
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs args)
    {
        if (args.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff
            or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            Stop("Windows session locked or disconnected");
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Suspend)
            Stop("Windows suspended");
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs args) => Stop("Windows session ending");

    internal static bool IsOnInputDesktop()
    {
        const uint readObjects = 0x0001;
        const int nameIndex = 2;
        nint input = OpenInputDesktop(0, false, readObjects);
        if (input == 0)
            return false;
        try
        {
            var inputName = new StringBuilder(128);
            var currentName = new StringBuilder(128);
            return GetUserObjectInformation(input, nameIndex, inputName, 256, out _) &&
                GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), nameIndex, currentName, 256, out _) &&
                string.Equals(inputName.ToString(), currentName.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(input);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LowLevelKey
    {
        internal uint VirtualKey;
        internal uint ScanCode;
        internal uint Flags;
        private uint time;
        private nuint extraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        private nint window;
        private uint message;
        private nuint wParam;
        private nint lParam;
        private uint time;
        private int x;
        private int y;
        private uint privateData;
    }

    private delegate nint HookProc(int code, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int type, HookProc callback, nint module, uint thread);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "GetMessageW", SetLastError = true)]
    private static extern int GetMessage(out Message message, nint window, uint minimum, uint maximum);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out Message message, nint window, uint minimum, uint maximum, uint remove);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern nint DispatchMessage(ref Message message);

    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint thread, uint message, nuint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandle(string? module);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern nint OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);

    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint thread);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(nint desktop);

    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(nint handle, int index, StringBuilder buffer, uint length, out uint needed);
}
