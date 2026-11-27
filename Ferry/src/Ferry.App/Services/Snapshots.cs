using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ferry.App.ViewModels;
using Ferry.App.Views;
using Ferry.Core;

namespace Ferry.App.Services;

/// <summary>
/// Renders every screen with sample data to PNG files (run Ferry with --snapshot &lt;folder&gt;).
/// Used to review the design and for the README; it never touches the network.
/// </summary>
public static class SnapshotRenderer
{
    public static void Run(string directory)
    {
        Directory.CreateDirectory(directory);
        var demo = new DemoService();
        var viewModel = new MainViewModel(demo, new DemoHost());
        var window = new MainWindow
        {
            DataContext = viewModel,
            Width = 1180,
            Height = 760,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowActivated = false,
            ShowInTaskbar = false,
        };
        window.Show();

        foreach (var dark in new[] { true, false })
        {
            ThemeManager.Load(dark);
            var theme = dark ? "dark" : "light";
            foreach (var page in new[] { AppPage.Transfers, AppPage.Devices, AppPage.Settings })
            {
                viewModel.CurrentPage = page;
                Capture(window, Path.Combine(directory, $"{page.ToString().ToLowerInvariant()}-{theme}.png"));
            }
        }

        ThemeManager.Load(true);
        viewModel.CurrentPage = AppPage.Transfers;
        Capture(window, Path.Combine(directory, "transfers-full-dark.png"), height: 1280);

        viewModel.Overlay = new PairingViewModel(viewModel, new PairingSession(DemoService.VmId, "WIN10-VM", "482913", isIncoming: true));
        Capture(window, Path.Combine(directory, "pairing-dark.png"));
        viewModel.Overlay = null;

        viewModel.IsDragOver = true;
        Capture(window, Path.Combine(directory, "drop-dark.png"));
        viewModel.IsDragOver = false;

        ThemeManager.Load(false);
        demo.Empty = true;
        viewModel.Refresh();
        Capture(window, Path.Combine(directory, "empty-light.png"));

        window.IsExiting = true;
        window.Close();
    }

    /// <summary>Renders the window's content at a fixed design size, independent of the screen it's on.</summary>
    static void Capture(Window window, string path, double width = 1180, double height = 760)
    {
        Pump(TimeSpan.FromMilliseconds(500));
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        Pump(TimeSpan.FromMilliseconds(150));
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));

        var dpi = VisualTreeHelper.GetDpi(root);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(width * dpi.DpiScaleX), (int)Math.Ceiling(height * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    static void Pump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = duration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    sealed class DemoHost : IAppHost
    {
        public IReadOnlyList<string>? PickFiles() => null;

        public IReadOnlyList<string>? PickFolders() => null;

        public string? PickFolder(string title, string? initialDirectory) => null;

        public void Reveal(string path)
        {
        }

        public void Open(string path)
        {
        }

        public void CopyText(string text)
        {
        }

        public void ApplyTheme(string theme) => ThemeManager.Apply(theme);

        public bool StartWithWindows { get; set; }

        public string DataDirectory => Path.GetTempPath();

        public void BringToFront()
        {
        }
    }
}

/// <summary>Plausible sample data for snapshots.</summary>
public sealed class DemoService : IFerryService
{
    public const string VmId = "7c1e0d5b9a3f42e6b8d1c4a7f0e93b26d5a8c1f4e7b0d3a6c9f2e5b8a1d4c7f0";
    const string LaptopId = "2b9f6e3a1d8c4b7e0f5a2d9c6b3e8f1a4d7c0b5e2f9a6d3c8b1e4f7a0d5c2b9e";
    const string MediaId = "e4a7d0c3b6f9e2a5d8c1b4f7e0a3d6c9b2f5e8a1d4c7b0f3e6a9d2c5b8f1e4a7";

    readonly FerrySettings _settings = new()
    {
        DeviceName = "DESKTOP-K3N8Q2",
        DownloadDirectory = @"C:\Users\you\Downloads\Ferry",
    };

    public bool Empty { get; set; }

    public LocalDeviceInfo LocalDevice => new("demo", "4F2A-9C1D", _settings.DeviceName, 52830,
        ["192.168.1.24", "192.168.56.1"], "http://192.168.1.24:52830/");

    public FerrySettings Settings => _settings.Clone();

    public void UpdateSettings(FerrySettings settings)
    {
        _settings.DeviceName = settings.DeviceName;
        _settings.Theme = settings.Theme;
    }

    public IReadOnlyList<TransferSnapshot> GetTransfers()
    {
        if (Empty) return [];
        var now = DateTime.UtcNow;
        const long GB = 1L << 30, MB = 1L << 20;
        return
        [
            new(Guid.Parse("00000000-0000-0000-0000-000000000001"), TransferDirection.Outgoing, TransferState.Transferring, "dev-environment.vhdx", false, 1,
                VmId, "WIN10-VM", 24 * GB, (long)(24 * GB * 0.62), 412 * MB, TimeSpan.FromSeconds(22), null, null, false, now.AddMinutes(-1), null),
            new(Guid.Parse("00000000-0000-0000-0000-000000000002"), TransferDirection.Incoming, TransferState.Transferring, "Project Assets", true, 1204,
                VmId, "WIN10-VM", (long)(3.2 * GB), (long)(3.2 * GB * 0.18), 96 * MB, TimeSpan.FromSeconds(28), null, null, false, now.AddMinutes(-2), null),
            new(Guid.Parse("00000000-0000-0000-0000-000000000003"), TransferDirection.Incoming, TransferState.AwaitingApproval, "vm-logs.zip", false, 1,
                VmId, "WIN10-VM", 248 * MB, 0, 0, null, null, null, false, now, null),
            new(Guid.Parse("00000000-0000-0000-0000-000000000004"), TransferDirection.Outgoing, TransferState.WaitingForDevice, "Backups", true, 412,
                LaptopId, "STUDIO-LAPTOP", (long)(12.4 * GB), (long)(12.4 * GB * 0.4), 0, null, null, null, false, now.AddMinutes(-30), null),
            new(Guid.Parse("00000000-0000-0000-0000-000000000005"), TransferDirection.Incoming, TransferState.Completed, "setup-tools.zip", false, 1,
                VmId, "WIN10-VM", 248 * MB, 248 * MB, 0, null, null, @"C:\Users\you\Downloads\Ferry\setup-tools.zip", false, now.AddHours(-3), now.AddHours(-3)),
            new(Guid.Parse("00000000-0000-0000-0000-000000000006"), TransferDirection.Outgoing, TransferState.Completed, "drivers", true, 36,
                VmId, "WIN10-VM", (long)(1.1 * GB), (long)(1.1 * GB), 0, null, null, @"C:\drivers", false, now.AddHours(-4), now.AddHours(-4)),
            new(Guid.Parse("00000000-0000-0000-0000-000000000007"), TransferDirection.Incoming, TransferState.Failed, "huge-archive.7z", false, 1,
                VmId, "WIN10-VM", 40 * GB, 9 * GB, 0, null, "Not enough free space on D: — the transfer needs 31.0 GB but only 12.4 GB is free.", null, false,
                now.AddDays(-1), now.AddDays(-1)),
            new(Guid.Parse("00000000-0000-0000-0000-000000000008"), TransferDirection.Outgoing, TransferState.Canceled, "old-build", true, 2210,
                LaptopId, "STUDIO-LAPTOP", 2 * GB, GB, 0, null, null, null, false, now.AddDays(-1).AddHours(-2), now.AddDays(-1).AddHours(-2)),
        ];
    }

    public IReadOnlyList<DeviceSnapshot> GetDevices() =>
    [
        new(VmId, "WIN10-VM", IsPaired: true, IsOnline: true, "192.168.56.101", DateTime.UtcNow, AutoAccept: true, CanPair: false, Problem: null),
        new(LaptopId, "STUDIO-LAPTOP", IsPaired: true, IsOnline: false, null, DateTime.UtcNow.AddHours(-2), AutoAccept: false, CanPair: false, Problem: null),
        new(MediaId, "MEDIA-PC", IsPaired: false, IsOnline: true, "192.168.1.31", DateTime.UtcNow, AutoAccept: false, CanPair: true, Problem: null),
    ];

    public IReadOnlyList<ThroughputSample> GetThroughputHistory()
    {
        if (Empty) return new ThroughputSample[60];
        var random = new Random(4);
        var samples = new ThroughputSample[60];
        for (int i = 0; i < 60; i++)
        {
            double ramp = Math.Min(1, Math.Max(0, (i - 8) / 10.0));
            var down = ramp * (412 + random.Next(-28, 22)) * (1 << 20);
            var up = Math.Min(1, Math.Max(0, (i - 30) / 6.0)) * (96 + random.Next(-12, 12)) * (1 << 20);
            samples[i] = new ThroughputSample(down, up);
        }

        return samples;
    }

    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    public event EventHandler<PairingSession>? PairingRequested
    {
        add { }
        remove { }
    }

    public event EventHandler<TransferSnapshot>? OfferReceived
    {
        add { }
        remove { }
    }

    public event EventHandler<TransferSnapshot>? TransferFinished
    {
        add { }
        remove { }
    }

    public Task<PairingSession> PairAsync(string deviceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new PairingSession(deviceId, "MEDIA-PC", "482913", isIncoming: false));

    public Task<DeviceSnapshot> ConnectToAddressAsync(string address, CancellationToken cancellationToken = default) =>
        Task.FromResult(GetDevices()[2]);

    public void Rescan()
    {
    }

    public void ForgetDevice(string deviceId)
    {
    }

    public void SetAutoAccept(string deviceId, bool autoAccept)
    {
    }

    public Task<Guid> SendAsync(string deviceId, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        Task.FromResult(Guid.NewGuid());

    public void AcceptTransfer(Guid id)
    {
    }

    public void DeclineTransfer(Guid id)
    {
    }

    public void PauseTransfer(Guid id)
    {
    }

    public void ResumeTransfer(Guid id)
    {
    }

    public void CancelTransfer(Guid id)
    {
    }

    public void RemoveTransfer(Guid id)
    {
    }

    public void ClearFinishedTransfers()
    {
    }
}
