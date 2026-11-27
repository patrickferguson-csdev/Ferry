using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Ferry.App.Controls;
using Ferry.App.Services;
using Ferry.App.ViewModels;
using Ferry.App.Views;
using Ferry.Core;

namespace Ferry.App;

public partial class App : Application
{
    FerryNode? _node;
    SingleInstance? _instance;
    TrayIcon? _tray;
    MainWindow? _window;
    MainViewModel? _viewModel;
    DispatcherTimer? _tooltipTimer;
    IntPtr _smallIcon;
    IntPtr _largeIcon;
    string _dataDirectory = "";
    bool _exiting;
    bool _windowClosed;

    string PlacementFile => Path.Combine(_dataDirectory, "window.json");

    string TrayHintFile => Path.Combine(_dataDirectory, ".tray-hint-shown");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var arguments = AppArguments.Parse(e.Args);

        if (arguments.SnapshotDirectory is not null)
        {
            SnapshotRenderer.Run(arguments.SnapshotDirectory);
            Shutdown();
            return;
        }

        var instanceName = arguments.Profile is null ? "Ferry" : $"Ferry.{arguments.Profile}";
        _instance = SingleInstance.TryAcquire(instanceName);
        if (_instance is null)
        {
            SingleInstance.SignalExisting(instanceName);
            Shutdown();
            return;
        }

        _dataDirectory = FerryPaths.GetDefaultRoot(arguments.Profile);
        Directory.CreateDirectory(_dataDirectory);
        Log.Initialize(Path.Combine(_dataDirectory, "logs"));
        HookUnhandledExceptions();

        try
        {
            _node = new FerryNode(new FerryOptions
            {
                DataDirectory = _dataDirectory,
                InstallerPath = FindShareableExecutable(),
                LoopbackOnly = arguments.LocalOnly,
                EnableDiscovery = !arguments.LocalOnly,
                EnableGatewayProbe = !arguments.LocalOnly,
            });
            ThemeManager.Apply(_node.Settings.Theme);
            _node.Start();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Log.Error("Ferry couldn't start.", ex);
            MessageBox.Show($"Ferry couldn't start.\n\n{ex.Message}", "Ferry", MessageBoxButton.OK, MessageBoxImage.Error);
            _instance.Dispose();
            Shutdown(1);
            return;
        }

        var host = new AppHost(() => _window is { IsVisible: true } ? _window : null, _dataDirectory, Environment.ProcessPath ?? "", ShowMainWindow);
        _viewModel = new MainViewModel(_node, host);
        _window = new MainWindow { DataContext = _viewModel };
        _window.RestorePlacement(PlacementFile);
        _window.HideOnClose = () => _node.Settings.MinimizeToTray;
        _window.HiddenToTray += (_, _) => OnHiddenToTray();
        _window.Closed += (_, _) =>
        {
            _windowClosed = true;
            ExitApplication();
        };

        CreateTrayIcon();
        _node.OfferReceived += (_, offer) => Dispatcher.BeginInvoke(() => OnOfferReceived(offer));
        _node.TransferFinished += (_, transfer) => Dispatcher.BeginInvoke(() => OnTransferFinished(transfer));
        _instance.ActivationRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);

        if (!arguments.Minimized) _window.Show();
    }

    /// <summary>A published single-file Ferry.exe can be served to other PCs; a developer build can't.</summary>
    static string? FindShareableExecutable()
    {
        var path = Environment.ProcessPath;
        if (path is null) return null;
        var isSingleFile = !File.Exists(Path.Combine(AppContext.BaseDirectory, "Ferry.Core.dll"));
        return isSingleFile ? path : null;
    }

    public void ShowMainWindow()
    {
        if (_window is null || _exiting) return;
        if (!_window.IsVisible) _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        _window.Topmost = true;
        _window.Topmost = false;
        _window.Focus();
    }

    void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;

        if (_window is not null)
        {
            _window.SavePlacement(PlacementFile);
            _window.IsExiting = true;
            if (!_windowClosed) _window.Close();
        }

        _tooltipTimer?.Stop();
        _tray?.Dispose();
        TrayIcon.DestroyIconHandle(_smallIcon);
        TrayIcon.DestroyIconHandle(_largeIcon);

        try
        {
            _node?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException ex)
        {
            Log.Error("Shutdown didn't complete cleanly.", ex);
        }

        Log.Shutdown();
        _instance?.Dispose();
        Shutdown();
    }

    // ---- Notification area ------------------------------------------------------------------

    void CreateTrayIcon()
    {
        _smallIcon = TrayIcon.LoadAppIcon(TrayIcon.SmallIconSize);
        _largeIcon = TrayIcon.LoadAppIcon(TrayIcon.LargeIconSize);
        _tray = new TrayIcon("Ferry", _smallIcon, _largeIcon);
        _tray.Activated += (_, _) => ShowMainWindow();
        _tray.NotificationClicked += (_, _) => ShowMainWindow();
        _tray.ContextMenuRequested += (_, _) => _tray.ShowContextMenu(BuildTrayMenu());

        _tooltipTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _tooltipTimer.Tick += (_, _) => UpdateTrayTooltip();
        _tooltipTimer.Start();
    }

    ContextMenu BuildTrayMenu()
    {
        var menu = new ContextMenu();

        var open = new MenuItem { Header = "Open Ferry", FontWeight = FontWeights.SemiBold };
        Ui.SetGlyph(open, "");
        open.Click += (_, _) => ShowMainWindow();

        var send = new MenuItem { Header = "Send files…" };
        Ui.SetGlyph(send, "");
        send.Click += async (_, _) =>
        {
            ShowMainWindow();
            if (_viewModel is not null) await _viewModel.PickAndSendFilesAsync();
        };

        var quit = new MenuItem { Header = "Quit Ferry" };
        Ui.SetGlyph(quit, "");
        quit.Click += (_, _) => ExitApplication();

        menu.Items.Add(open);
        menu.Items.Add(send);
        menu.Items.Add(new Separator());
        menu.Items.Add(quit);
        return menu;
    }

    void UpdateTrayTooltip()
    {
        if (_node is null || _tray is null) return;
        var active = _node.GetTransfers().Where(t => t.State == TransferState.Transferring).ToList();
        if (active.Count == 0)
        {
            _tray.SetTooltip("Ferry");
            return;
        }

        var total = active.Sum(t => t.TotalBytes);
        var done = active.Sum(t => t.BytesDone);
        var percent = total > 0 ? (int)(done * 100 / total) : 0;
        _tray.SetTooltip(active.Count == 1
            ? $"Ferry · {active[0].Name} · {percent}%"
            : $"Ferry · {active.Count} transfers · {percent}%");
    }

    void OnHiddenToTray()
    {
        if (File.Exists(TrayHintFile)) return;
        _tray?.ShowNotification("Ferry is still running", "It keeps receiving files in the background. Right-click the Ferry icon to quit.");
        try
        {
            File.WriteAllText(TrayHintFile, DateTime.UtcNow.ToString("O"));
        }
        catch (IOException)
        {
        }
    }

    bool IsWindowInForeground => _window is { IsVisible: true, IsActive: true };

    void OnOfferReceived(TransferSnapshot offer)
    {
        if (_viewModel is not null) _viewModel.CurrentPage = AppPage.Transfers;
        if (IsWindowInForeground) return;
        _tray?.ShowNotification($"{offer.PeerName} wants to send you files",
            $"{offer.Name} · {Formatting.Bytes(offer.TotalBytes)}. Open Ferry to accept or decline.");
    }

    void OnTransferFinished(TransferSnapshot transfer)
    {
        if (_node is null || !_node.Settings.NotifyOnComplete || IsWindowInForeground) return;
        var incoming = transfer.Direction == TransferDirection.Incoming;
        (string Title, string Message)? notification = transfer.State switch
        {
            TransferState.Completed when incoming => ($"Received {transfer.Name}", $"{Formatting.Bytes(transfer.TotalBytes)} from {transfer.PeerName}"),
            TransferState.Completed => ($"Sent {transfer.Name}", $"{transfer.PeerName} received {Formatting.Bytes(transfer.TotalBytes)}."),
            TransferState.Failed => ($"Couldn't {(incoming ? "receive" : "send")} {transfer.Name}", transfer.Error ?? "The transfer failed."),
            TransferState.Declined when !incoming => ($"{transfer.PeerName} declined {transfer.Name}", "The files weren't sent."),
            _ => null,
        };
        if (notification is { } shown) _tray?.ShowNotification(shown.Title, shown.Message);
    }

    // ---- Errors -----------------------------------------------------------------------------

    void HookUnhandledExceptions()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            Log.Error("Unexpected error on the UI thread.", e.Exception);
            _viewModel?.ShowToast($"Something went wrong: {e.Exception.Message}", isError: true);
            e.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("Unobserved background error.", e.Exception);
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception exception) Log.Error("Fatal error.", exception);
        };
    }
}
