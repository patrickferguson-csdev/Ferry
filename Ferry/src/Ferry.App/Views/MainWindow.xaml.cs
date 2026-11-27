using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Ferry.App.ViewModels;

namespace Ferry.App.Views;

public partial class MainWindow : Window
{
    readonly DispatcherTimer _dragLeaveTimer;

    public MainWindow()
    {
        InitializeComponent();
        FitToWorkArea();
        _dragLeaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _dragLeaveTimer.Tick += (_, _) =>
        {
            _dragLeaveTimer.Stop();
            if (ViewModel is { } vm) vm.IsDragOver = false;
        };

        StateChanged += (_, _) => UpdateMaximizeButton();
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndProc);
        PreviewKeyDown += OnPreviewKeyDown;
        DragEnter += OnDragEnterOrOver;
        DragOver += OnDragEnterOrOver;
        DragLeave += (_, _) => _dragLeaveTimer.Start();
        Drop += OnDrop;
    }

    MainViewModel? ViewModel => DataContext as MainViewModel;

    /// <summary>When it returns true, closing the window hides it to the notification area instead.</summary>
    public Func<bool>? HideOnClose { get; set; }

    public bool IsExiting { get; set; }

    public event EventHandler? HiddenToTray;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!IsExiting && HideOnClose?.Invoke() == true)
        {
            e.Cancel = true;
            Hide();
            HiddenToTray?.Invoke(this, EventArgs.Empty);
        }

        base.OnClosing(e);
    }

    void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    void OnMaximizeRestore(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    void OnClose(object sender, RoutedEventArgs e) => Close();

    void UpdateMaximizeButton()
    {
        var maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Content = maximized ? "" : "";
        MaximizeButton.ToolTip = maximized ? "Restore" : "Maximize";
    }

    void OnBackdropClicked(object sender, MouseButtonEventArgs e) => ViewModel?.DismissOverlay();

    void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || ViewModel is not { IsOverlayVisible: true } vm) return;
        vm.DismissOverlay();
        e.Handled = true;
    }

    // ---- Drag and drop ----------------------------------------------------------------------

    void OnDragEnterOrOver(object sender, DragEventArgs e)
    {
        _dragLeaveTimer.Stop();
        var accept = e.Data.GetDataPresent(DataFormats.FileDrop) && ViewModel is { IsOverlayVisible: false };
        e.Effects = accept ? DragDropEffects.Copy : DragDropEffects.None;
        if (ViewModel is { } vm) vm.IsDragOver = accept;
        e.Handled = true;
    }

    async void OnDrop(object sender, DragEventArgs e)
    {
        _dragLeaveTimer.Stop();
        if (ViewModel is not { } vm) return;
        vm.IsDragOver = false;
        if (vm.IsOverlayVisible || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths) return;
        e.Handled = true;
        Activate();
        await vm.SendAsync(paths);
    }

    // ---- Window placement -------------------------------------------------------------------

    /// <summary>On small or highly scaled screens, start smaller than the design size so nothing hides behind the taskbar.</summary>
    void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Max(MinWidth, Math.Min(Width, area.Width - 48));
        Height = Math.Max(MinHeight, Math.Min(Height, area.Height - 32));
    }

    sealed record Placement(double Left, double Top, double Width, double Height, bool Maximized);

    public void RestorePlacement(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var placement = JsonSerializer.Deserialize<Placement>(File.ReadAllText(path));
            if (placement is null || placement.Width < MinWidth || placement.Height < MinHeight) return;

            var visible = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            var bounds = new Rect(placement.Left, placement.Top, placement.Width, placement.Height);
            if (!visible.IntersectsWith(new Rect(bounds.Left + 40, bounds.Top, Math.Max(1, bounds.Width - 80), 40))) return;

            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = placement.Left;
            Top = placement.Top;
            Width = placement.Width;
            Height = placement.Height;
            if (placement.Maximized) WindowState = WindowState.Maximized;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
    }

    public void SavePlacement(string path)
    {
        try
        {
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            if (bounds.IsEmpty) return;
            var placement = new Placement(bounds.Left, bounds.Top, bounds.Width, bounds.Height, WindowState == WindowState.Maximized);
            File.WriteAllText(path, JsonSerializer.Serialize(placement));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ---- Maximize within the work area (needed with a custom title bar) ----------------------

    IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmGetMinMaxInfo = 0x0024;
        if (message == WmGetMinMaxInfo) FitMaximizedToWorkArea(hwnd, lParam);
        return IntPtr.Zero;
    }

    static void FitMaximizedToWorkArea(IntPtr hwnd, IntPtr lParam)
    {
        const int MonitorDefaultToNearest = 2;
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return;

        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return;

        var minMax = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        minMax.MaxPosition.X = info.Work.Left - info.Monitor.Left;
        minMax.MaxPosition.Y = info.Work.Top - info.Monitor.Top;
        minMax.MaxSize.X = info.Work.Right - info.Work.Left;
        minMax.MaxSize.Y = info.Work.Bottom - info.Work.Top;
        Marshal.StructureToPtr(minMax, lParam, false);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public int Flags;
    }

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
