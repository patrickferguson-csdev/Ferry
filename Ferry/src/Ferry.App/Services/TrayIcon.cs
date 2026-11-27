using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace Ferry.App.Services;

/// <summary>
/// The notification-area icon, implemented directly on Shell_NotifyIcon so its menu can be a
/// regular, themed WPF context menu. Re-adds itself if Explorer restarts.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    const int CallbackMessage = 0x8000 + 1;
    const int NimAdd = 0;
    const int NimModify = 1;
    const int NimDelete = 2;
    const int NimSetVersion = 4;
    const int NifMessage = 0x01;
    const int NifIcon = 0x02;
    const int NifTip = 0x04;
    const int NifInfo = 0x10;
    const int NifShowTip = 0x80;
    const int NiifUser = 0x04;
    const int NiifLargeIcon = 0x20;
    const int NotifyIconVersion4 = 4;
    const int WmContextMenu = 0x007B;
    const int NinSelect = 0x0400;
    const int NinKeySelect = 0x0401;
    const int NinBalloonUserClick = 0x0405;

    readonly HwndSource _window;
    readonly int _taskbarCreatedMessage;
    readonly IntPtr _icon;
    readonly IntPtr _largeIcon;
    string _tooltip;
    long _lastActivation;
    bool _disposed;

    public TrayIcon(string tooltip, IntPtr icon, IntPtr largeIcon)
    {
        _tooltip = tooltip;
        _icon = icon;
        _largeIcon = largeIcon;
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
        _window = new HwndSource(new HwndSourceParameters("FerryNotifyIcon")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = 0x80, // WS_EX_TOOLWINDOW: never shows in the taskbar
        });
        _window.AddHook(WndProc);
        Add();
    }

    public event EventHandler? Activated;

    public event EventHandler? ContextMenuRequested;

    public event EventHandler? NotificationClicked;

    public void SetTooltip(string text)
    {
        _tooltip = text.Length > 127 ? text[..127] : text;
        var data = CreateData(NifTip | NifShowTip);
        Shell_NotifyIcon(NimModify, ref data);
    }

    public void ShowNotification(string title, string message)
    {
        var data = CreateData(NifInfo);
        data.szInfoTitle = title.Length > 63 ? title[..63] : title;
        data.szInfo = message.Length > 255 ? message[..255] : message;
        data.dwInfoFlags = NiifUser | NiifLargeIcon;
        data.hBalloonIcon = _largeIcon;
        Shell_NotifyIcon(NimModify, ref data);
    }

    public void ShowContextMenu(ContextMenu menu)
    {
        // The menu's window must be in the foreground, or it won't close when you click elsewhere.
        SetForegroundWindow(_window.Handle);
        menu.Placement = PlacementMode.MousePoint;
        menu.Opened += (_, _) =>
        {
            if (PresentationSource.FromVisual(menu) is HwndSource source) SetForegroundWindow(source.Handle);
        };
        menu.IsOpen = true;
    }

    NotifyIconData CreateData(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(),
        hWnd = _window.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _icon,
        szTip = _tooltip,
        szInfo = "",
        szInfoTitle = "",
    };

    void Add()
    {
        var data = CreateData(NifMessage | NifIcon | NifTip | NifShowTip);
        Shell_NotifyIcon(NimAdd, ref data);
        data.uTimeoutOrVersion = NotifyIconVersion4;
        Shell_NotifyIcon(NimSetVersion, ref data);
    }

    IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == CallbackMessage)
        {
            switch ((int)(lParam.ToInt64() & 0xFFFF))
            {
                case NinSelect:
                case NinKeySelect:
                    // Windows can report one click twice; ignore repeats within a moment.
                    var now = Environment.TickCount64;
                    if (now - _lastActivation > 400) Activated?.Invoke(this, EventArgs.Empty);
                    _lastActivation = now;
                    break;
                case WmContextMenu:
                    ContextMenuRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case NinBalloonUserClick:
                    NotificationClicked?.Invoke(this, EventArgs.Empty);
                    break;
            }

            handled = true;
        }
        else if (message == _taskbarCreatedMessage)
        {
            Add();
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var data = CreateData(0);
        Shell_NotifyIcon(NimDelete, ref data);
        _window.RemoveHook(WndProc);
        _window.Dispose();
    }

    /// <summary>Creates an HICON of the requested size from the icon embedded in the app.</summary>
    public static IntPtr LoadAppIcon(int size)
    {
        var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Ferry;component/Assets/Ferry.ico"));
        if (resource is null) return IntPtr.Zero;

        byte[] data;
        using (var stream = resource.Stream)
        using (var buffer = new MemoryStream())
        {
            stream.CopyTo(buffer);
            data = buffer.ToArray();
        }

        // Pick the smallest image at least as large as requested (or the largest one).
        int count = BitConverter.ToUInt16(data, 4);
        int best = -1, bestSize = 0;
        for (int i = 0; i < count; i++)
        {
            var entry = 6 + i * 16;
            int width = data[entry] == 0 ? 256 : data[entry];
            bool better = best < 0
                          || (width >= size && (bestSize < size || width < bestSize))
                          || (bestSize < size && width > bestSize);
            if (!better) continue;
            best = i;
            bestSize = width;
        }

        if (best < 0) return IntPtr.Zero;
        var chosen = 6 + best * 16;
        var length = BitConverter.ToInt32(data, chosen + 8);
        var offset = BitConverter.ToInt32(data, chosen + 12);
        var image = new byte[length];
        Buffer.BlockCopy(data, offset, image, 0, length);
        return CreateIconFromResourceEx(image, (uint)length, true, 0x00030000, size, size, 0);
    }

    public static int SmallIconSize => Math.Max(16, GetSystemMetrics(49));

    public static int LargeIconSize => Math.Max(32, GetSystemMetrics(11));

    public static void DestroyIconHandle(IntPtr icon)
    {
        if (icon != IntPtr.Zero) DestroyIcon(icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public int dwState;
        public int dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        public int uTimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool Shell_NotifyIcon(int message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    static extern IntPtr CreateIconFromResourceEx(byte[] data, uint size, bool isIcon, uint version, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    static extern int GetSystemMetrics(int index);
}
