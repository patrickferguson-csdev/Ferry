using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using Ferry.Core;

namespace Ferry.App.ViewModels;

public enum AppPage
{
    Transfers,
    Devices,
    Settings,
}

public sealed class MainViewModel : ObservableObject
{
    readonly IFerryService _service;
    readonly IAppHost _host;
    readonly Dispatcher _dispatcher;
    readonly DispatcherTimer _refreshTimer;
    readonly DispatcherTimer _toastTimer;
    int _refreshQueued;
    AppPage _currentPage = AppPage.Transfers;
    object? _overlay;
    string _deviceName = "";
    string _statusText = "";
    bool _hasOnlineDevices;
    string? _toastMessage;
    bool _toastIsError;
    bool _isDragOver;
    string _dropTitle = "";
    string _dropSubtitle = "";

    public MainViewModel(IFerryService service, IAppHost host)
    {
        _service = service;
        _host = host;
        _dispatcher = Dispatcher.CurrentDispatcher;

        Transfers = new TransfersViewModel(this, service, host);
        Devices = new DevicesViewModel(this, service, host);
        Settings = new SettingsViewModel(this, service, host);
        DismissToastCommand = new RelayCommand(() => ToastMessage = null);

        _service.Changed += (_, _) => QueueRefresh();
        _service.PairingRequested += (_, session) => _dispatcher.BeginInvoke(() =>
        {
            ShowPairing(session);
            _host.BringToFront();
        });

        _toastTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = TimeSpan.FromSeconds(5) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastMessage = null;
        };

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        _refreshTimer.Tick += (_, _) => Refresh();
        _refreshTimer.Start();
        Refresh();
    }

    public TransfersViewModel Transfers { get; }

    public DevicesViewModel Devices { get; }

    public SettingsViewModel Settings { get; }

    public ICommand DismissToastCommand { get; }

    public IAppHost Host => _host;

    // ---- Navigation -------------------------------------------------------------------------

    public AppPage CurrentPage
    {
        get => _currentPage;
        set
        {
            if (!Set(ref _currentPage, value)) return;
            OnPropertyChanged(nameof(CurrentPageViewModel));
            OnPropertyChanged(nameof(IsTransfersPage));
            OnPropertyChanged(nameof(IsDevicesPage));
            OnPropertyChanged(nameof(IsSettingsPage));
            if (value == AppPage.Devices) _service.Rescan();
        }
    }

    public object CurrentPageViewModel => _currentPage switch
    {
        AppPage.Devices => Devices,
        AppPage.Settings => Settings,
        _ => Transfers,
    };

    public bool IsTransfersPage
    {
        get => _currentPage == AppPage.Transfers;
        set
        {
            if (value) CurrentPage = AppPage.Transfers;
        }
    }

    public bool IsDevicesPage
    {
        get => _currentPage == AppPage.Devices;
        set
        {
            if (value) CurrentPage = AppPage.Devices;
        }
    }

    public bool IsSettingsPage
    {
        get => _currentPage == AppPage.Settings;
        set
        {
            if (value) CurrentPage = AppPage.Settings;
        }
    }

    // ---- Sidebar status ---------------------------------------------------------------------

    public string DeviceName
    {
        get => _deviceName;
        private set => Set(ref _deviceName, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public bool HasOnlineDevices
    {
        get => _hasOnlineDevices;
        private set => Set(ref _hasOnlineDevices, value);
    }

    // ---- Refresh ----------------------------------------------------------------------------

    void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 0)
            _dispatcher.BeginInvoke(DispatcherPriority.Background, Refresh);
    }

    public void Refresh()
    {
        Interlocked.Exchange(ref _refreshQueued, 0);
        var devices = _service.GetDevices();
        var local = _service.LocalDevice;
        Devices.Update(devices, local);
        Transfers.Update(_service.GetTransfers(), _service.GetThroughputHistory());

        DeviceName = local.Name;
        var paired = devices.Where(d => d.IsPaired).ToList();
        var online = paired.Where(d => d.IsOnline).ToList();
        HasOnlineDevices = online.Count > 0;
        StatusText = paired.Count == 0
            ? "No paired devices yet"
            : online.Count switch
            {
                0 => paired.Count == 1 ? $"{paired[0].Name} is offline" : "Paired devices are offline",
                1 => $"Connected to {online[0].Name}",
                _ => $"Connected to {online.Count} devices",
            };
        UpdateDropText();
    }

    // ---- Sending ----------------------------------------------------------------------------

    public async Task SendAsync(IReadOnlyList<string> paths, string? deviceId = null)
    {
        if (paths.Count == 0) return;

        if (deviceId is null)
        {
            var paired = Devices.Paired.ToList();
            var online = paired.Where(d => d.IsOnline).ToList();
            if (paired.Count == 0)
            {
                ShowToast("Pair a device first, then send your files.", isError: true);
                CurrentPage = AppPage.Devices;
                return;
            }

            if (paired.Count == 1) deviceId = paired[0].Id;
            else if (online.Count == 1) deviceId = online[0].Id;
            else
            {
                Overlay = new SendTargetViewModel(this, paths, paired);
                return;
            }
        }

        try
        {
            await _service.SendAsync(deviceId, paths);
            CurrentPage = AppPage.Transfers;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            ShowToast(ex is UnauthorizedAccessException ? "Ferry isn't allowed to read some of those files." : ex.Message, isError: true);
        }

        Refresh();
    }

    public async Task PickAndSendFilesAsync(string? deviceId = null)
    {
        var files = _host.PickFiles();
        if (files is { Count: > 0 }) await SendAsync(files, deviceId);
    }

    public async Task PickAndSendFoldersAsync(string? deviceId = null)
    {
        var folders = _host.PickFolders();
        if (folders is { Count: > 0 }) await SendAsync(folders, deviceId);
    }

    // ---- Drag and drop ----------------------------------------------------------------------

    public bool IsDragOver
    {
        get => _isDragOver;
        set => Set(ref _isDragOver, value);
    }

    public string DropTitle
    {
        get => _dropTitle;
        private set => Set(ref _dropTitle, value);
    }

    public string DropSubtitle
    {
        get => _dropSubtitle;
        private set => Set(ref _dropSubtitle, value);
    }

    void UpdateDropText()
    {
        var paired = Devices.Paired;
        var online = paired.Where(d => d.IsOnline).ToList();
        if (paired.Count == 0)
        {
            DropTitle = "Pair a device first";
            DropSubtitle = "Open Devices to pair this PC with another one.";
        }
        else if (paired.Count == 1 || online.Count == 1)
        {
            var target = paired.Count == 1 ? paired[0] : online[0];
            DropTitle = $"Drop to send to {target.Name}";
            DropSubtitle = target.IsOnline
                ? "Your files start sending right away."
                : $"{target.Name} is offline. Your files will send as soon as it's back.";
        }
        else
        {
            DropTitle = "Drop to choose a device";
            DropSubtitle = "You'll pick which device gets the files.";
        }
    }

    // ---- Overlays & toasts ------------------------------------------------------------------

    public object? Overlay
    {
        get => _overlay;
        set
        {
            var previous = _overlay;
            if (!Set(ref _overlay, value)) return;
            (previous as IDisposable)?.Dispose();
            OnPropertyChanged(nameof(IsOverlayVisible));
        }
    }

    public bool IsOverlayVisible => _overlay is not null;

    public void CloseOverlay(object overlay)
    {
        if (ReferenceEquals(_overlay, overlay)) Overlay = null;
    }

    public void DismissOverlay()
    {
        if (_overlay is IDismissable dismissable) dismissable.Dismiss();
        else Overlay = null;
    }

    public void ShowPairing(PairingSession session)
    {
        if (_overlay is PairingViewModel { IsFinished: false } existing && existing.PeerId != session.PeerId) existing.Dismiss();
        Overlay = new PairingViewModel(this, session);
    }

    public void ShowConfirmation(string title, string message, string confirmText, bool isDanger, Action onConfirm) =>
        Overlay = new ConfirmViewModel(this, title, message, confirmText, isDanger, onConfirm);

    public string? ToastMessage
    {
        get => _toastMessage;
        private set
        {
            if (Set(ref _toastMessage, value)) OnPropertyChanged(nameof(IsToastVisible));
        }
    }

    public bool IsToastVisible => _toastMessage is not null;

    public bool ToastIsError
    {
        get => _toastIsError;
        private set => Set(ref _toastIsError, value);
    }

    public void ShowToast(string message, bool isError = false)
    {
        ToastIsError = isError;
        ToastMessage = message;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(isError ? 7 : 4);
        _toastTimer.Start();
    }
}
