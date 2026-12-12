using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;

namespace VrInputRelay.App;

/// <summary>One entry in the notification-area menu.</summary>
/// <param name="Text">The label, or null for a separator.</param>
/// <param name="Action">What choosing it does.</param>
/// <param name="Enabled">Whether it can be chosen.</param>
/// <param name="IsDefault">Whether it is shown in bold as the click action.</param>
internal sealed record TrayMenuItem(string? Text, Action? Action = null, bool Enabled = true, bool IsDefault = false)
{
    public static TrayMenuItem Separator { get; } = new(Text: null);
}

/// <summary>
/// A notification-area icon built on <c>Shell_NotifyIcon</c>, with a click action,
/// a context menu, a tooltip, and balloon notifications. Create and use it on the
/// UI thread; WinUI's message loop delivers its window messages.
/// </summary>
internal sealed partial class TrayIcon : IDisposable
{
    private const string ClassName = "VrInputRelay.TrayWindow";
    private const uint CallbackMessage = 0x8000 + 1;
    private const uint IconId = 1;

    private const uint NimAdd = 0, NimModify = 1, NimDelete = 2, NimSetVersion = 4;
    private const uint NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4, NifInfo = 0x10, NifShowTip = 0x80;
    private const uint NotifyIconVersion4 = 4;
    private const uint NiifInfo = 0x1;
    private const uint WmSettingChange = 0x1A, WmThemeChanged = 0x031A;
    private const int NinSelect = 0x400, NinKeySelect = 0x401, WmContextMenu = 0x7B;
    private const uint MfString = 0, MfGrayed = 0x1, MfSeparator = 0x800;
    private const uint TpmRightButton = 0x2, TpmReturnCommand = 0x100, TpmNoNotify = 0x80;

    private readonly WindowProcedure procedure;
    private readonly nint window;
    private readonly uint taskbarCreated;
    private nint icon;
    private string? iconFile;
    private bool monochrome;
    private string tooltip;
    private bool disposed;

    /// <summary>Adds the icon.</summary>
    /// <param name="tooltip">The hover text.</param>
    /// <param name="monochrome">Whether to follow the Windows taskbar theme.</param>
    public TrayIcon(string tooltip, bool monochrome)
    {
        this.tooltip = tooltip;
        this.monochrome = monochrome;
        procedure = OnMessage;
        nint instance = GetModuleHandleW(null);
        var windowClass = new WindowClass
        {
            Size = (uint)Marshal.SizeOf<WindowClass>(),
            Procedure = Marshal.GetFunctionPointerForDelegate(procedure),
            Instance = instance,
            ClassName = ClassName
        };
        RegisterClassExW(ref windowClass);
        window = CreateWindowExW(0, ClassName, "VR Input Relay", 0, 0, 0, 0, 0, 0, 0, instance, 0);
        taskbarCreated = RegisterWindowMessageW("TaskbarCreated");

        Add();
    }

    /// <summary>Raised when the icon is clicked or selected with the keyboard.</summary>
    public event Action? Activated;

    /// <summary>Builds the context menu each time it opens.</summary>
    public Func<IReadOnlyList<TrayMenuItem>>? MenuItems { get; set; }

    /// <summary>Applies the tray icon preference immediately.</summary>
    public void SetMonochrome(bool enabled)
    {
        monochrome = enabled;
        UpdateArtwork();
    }

    /// <summary>Changes the hover text.</summary>
    public void SetTooltip(string text)
    {
        tooltip = text;
        var data = Data(NifTip | NifShowTip);
        Shell_NotifyIconW(NimModify, ref data);
    }

    /// <summary>Shows a balloon notification from the icon.</summary>
    public void ShowNotification(string title, string text)
    {
        var data = Data(NifInfo);
        data.InfoTitle = Truncate(title, 63);
        data.Info = Truncate(text, 255);
        data.InfoFlags = NiifInfo;
        Shell_NotifyIconW(NimModify, ref data);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        var data = Data(0);
        Shell_NotifyIconW(NimDelete, ref data);
        DestroyWindow(window);
        UnregisterClassW(ClassName, GetModuleHandleW(null));
        if (icon != 0)
            DestroyIcon(icon);
    }

    private void Add()
    {
        if (!LoadArtwork(ArtworkFile()))
            LoadArtwork("App.ico");
        var data = Data(NifMessage | NifIcon | NifTip | NifShowTip);
        Shell_NotifyIconW(NimAdd, ref data);
        data.VersionOrTimeout = NotifyIconVersion4;
        Shell_NotifyIconW(NimSetVersion, ref data);
    }

    private void UpdateArtwork()
    {
        string file = ArtworkFile();
        if (file == iconFile || !LoadArtwork(file))
            return;
        var data = Data(NifIcon);
        Shell_NotifyIconW(NimModify, ref data);
    }

    private string ArtworkFile()
    {
        if (!monochrome)
            return "App.ico";

        // The taskbar follows Windows mode, which can differ from the app's theme.
        const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        try
        {
            return Registry.GetValue(key, "SystemUsesLightTheme", 1) is 0 ? "TrayLight.ico" : "TrayDark.ico";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return "TrayDark.ico";
        }
    }

    private bool LoadArtwork(string file)
    {
        if (file == iconFile)
            return true;
        uint dpi = GetDpiForWindow(window);
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", file);
        nint replacement = LoadImageW(0, path, 1, GetSystemMetricsForDpi(49, dpi), GetSystemMetricsForDpi(50, dpi), 0x10);
        if (replacement == 0)
            return false;
        if (icon != 0)
            DestroyIcon(icon);
        icon = replacement;
        iconFile = file;
        return true;
    }

    private NotifyIconData Data(uint flags) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = window,
        Id = IconId,
        Flags = flags,
        CallbackMessage = CallbackMessage,
        Icon = icon,
        Tip = Truncate(tooltip, 127),
        Info = "",
        InfoTitle = ""
    };

    private nint OnMessage(nint hwnd, uint message, nint wParam, nint lParam)
    {
        if (message == CallbackMessage)
        {
            switch ((int)(lParam & 0xFFFF))
            {
                case NinSelect:
                case NinKeySelect:
                    Activated?.Invoke();
                    break;
                case WmContextMenu:
                    ShowMenu((short)(wParam & 0xFFFF), (short)((wParam >> 16) & 0xFFFF));
                    break;
            }
            return 0;
        }
        if (message == taskbarCreated && taskbarCreated != 0)
        {
            /* Explorer restarted; the icon must be added again. */
            Add();
            return 0;
        }
        if ((message is WmSettingChange or WmThemeChanged) && monochrome && window != 0 && !disposed)
            UpdateArtwork();
        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private void ShowMenu(int x, int y)
    {
        var items = MenuItems?.Invoke() ?? Array.Empty<TrayMenuItem>();
        nint menu = CreatePopupMenu();
        try
        {
            for (int index = 0; index < items.Count; index++)
            {
                var item = items[index];
                if (item.Text is null)
                {
                    AppendMenuW(menu, MfSeparator, 0, null);
                    continue;
                }
                AppendMenuW(menu, MfString | (item.Enabled ? 0 : MfGrayed), (nuint)(index + 1), item.Text);
                if (item.IsDefault)
                    SetMenuDefaultItem(menu, (uint)(index + 1), 0);
            }

            /* The menu closes when it loses focus only if this window is in the foreground. */
            SetForegroundWindow(window);
            int chosen = TrackPopupMenuEx(menu, TpmRightButton | TpmReturnCommand | TpmNoNotify, x, y, window, 0);
            PostMessageW(window, 0, 0, 0);
            if (chosen > 0 && chosen <= items.Count && items[chosen - 1] is { Enabled: true, Action: { } action })
                action();
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    private delegate nint WindowProcedure(nint window, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Size;
        public uint Style;
        public nint Procedure;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public string? MenuName;
        public string ClassName;
        public nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Info;
        public uint VersionOrTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WindowClass windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string className, nint instance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint extendedStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadImageW(nint instance, string name, uint type, int width, int height, uint load);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? text);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(nint menu, uint item, uint byPosition);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint menu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? name);
}
