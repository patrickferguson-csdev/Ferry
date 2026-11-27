using System.Windows.Input;
using System.Windows.Threading;
using Ferry.Core;

namespace Ferry.App.ViewModels;

/// <summary>Shows the pairing code and lets the person confirm it matches the other device.</summary>
public sealed class PairingViewModel : ObservableObject, IDismissable, IDisposable
{
    readonly MainViewModel _main;
    readonly PairingSession _session;
    readonly Dispatcher _dispatcher;
    DispatcherTimer? _closeTimer;

    public PairingViewModel(MainViewModel main, PairingSession session)
    {
        _main = main;
        _session = session;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _session.StateChanged += OnSessionStateChanged;
        ConfirmCommand = new RelayCommand(() => _session.Confirm(), () => IsAwaitingConfirmation);
        CancelCommand = new RelayCommand(Dismiss);
    }

    public ICommand ConfirmCommand { get; }

    public ICommand CancelCommand { get; }

    public string PeerId => _session.PeerId;

    public string PeerName => _session.PeerName;

    public string Code => _session.FormattedCode;

    public PairingState State => _session.State;

    public bool IsFinished => _session.IsFinished;

    public bool IsAwaitingConfirmation => _session.State == PairingState.WaitingForConfirmation;

    public bool IsWaitingForPeer => _session.State == PairingState.WaitingForPeer;

    public bool IsCompleted => _session.State == PairingState.Completed;

    public bool IsFailed => _session.State is PairingState.Rejected or PairingState.Failed;

    public bool ShowCode => !IsFailed && !IsCompleted;

    public string Title => _session.State switch
    {
        PairingState.Completed => "Paired",
        PairingState.Rejected or PairingState.Failed => "Pairing didn't finish",
        _ => _session.IsIncoming ? $"Pair with {PeerName}?" : $"Pairing with {PeerName}",
    };

    public string Message => _session.State switch
    {
        PairingState.Completed => $"{PeerName} and this PC can now send files to each other.",
        PairingState.Rejected or PairingState.Failed => _session.Message ?? "Pairing didn't finish.",
        _ => _session.IsIncoming
            ? $"{PeerName}{Origin} wants to pair with this PC. Only confirm if {PeerName} shows exactly the same code. If you didn't start pairing on another device, decline."
            : $"Check that {PeerName} shows the same code, then confirm on both devices.",
    };

    string Origin => string.IsNullOrEmpty(_session.PeerAddress) ? "" : $" ({_session.PeerAddress})";

    public string StatusText => _session.State switch
    {
        PairingState.WaitingForConfirmation when _session.RemoteConfirmed => $"{PeerName} confirmed. Confirm here to finish.",
        PairingState.WaitingForPeer => $"Waiting for {PeerName} to confirm…",
        _ => "",
    };

    public string CancelText => IsFinished ? "Close" : _session.IsIncoming ? "Decline" : "Cancel";

    void OnSessionStateChanged(object? sender, EventArgs e) => _dispatcher.BeginInvoke(() =>
    {
        OnPropertyChanged(string.Empty);
        CommandManager.InvalidateRequerySuggested();
        if (_session.State != PairingState.Completed || _closeTimer is not null) return;

        _closeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
        _closeTimer.Tick += (_, _) =>
        {
            _closeTimer.Stop();
            _main.CloseOverlay(this);
        };
        _closeTimer.Start();
        _main.Refresh();
    });

    public void Dismiss()
    {
        if (!_session.IsFinished) _session.Cancel();
        _main.CloseOverlay(this);
    }

    public void Dispose()
    {
        _session.StateChanged -= OnSessionStateChanged;
        _closeTimer?.Stop();
    }
}

/// <summary>Finds a device by IP address or name and starts pairing with it.</summary>
public sealed class AddDeviceViewModel : ObservableObject, IDismissable
{
    readonly MainViewModel _main;
    readonly IFerryService _service;
    string _address = "";
    string? _error;
    bool _isBusy;

    public AddDeviceViewModel(MainViewModel main, IFerryService service)
    {
        _main = main;
        _service = service;
        ConnectCommand = new RelayCommand(() => _ = ConnectAsync(), () => !IsBusy && Address.Trim().Length > 0);
        CancelCommand = new RelayCommand(Dismiss);
    }

    public ICommand ConnectCommand { get; }

    public ICommand CancelCommand { get; }

    public string Address
    {
        get => _address;
        set
        {
            if (!Set(ref _address, value ?? "")) return;
            Error = null;
            // Re-evaluate Connect now; WPF otherwise only re-checks after keyboard or mouse input,
            // so a pasted or programmatically filled address would leave the button disabled.
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public string? Error
    {
        get => _error;
        private set => Set(ref _error, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(ConnectText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public string ConnectText => IsBusy ? "Connecting…" : "Connect";

    async Task ConnectAsync()
    {
        IsBusy = true;
        Error = null;
        try
        {
            var device = await _service.ConnectToAddressAsync(Address);
            if (device.IsPaired)
            {
                _main.CloseOverlay(this);
                _main.ShowToast(device.IsOnline ? $"{device.Name} is already paired and connected." : $"{device.Name} is already paired. Connecting…");
                return;
            }

            var session = await _service.PairAsync(device.Id);
            _main.ShowPairing(session);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or System.Net.Sockets.SocketException
                                       or System.Security.Authentication.AuthenticationException)
        {
            Error = ex is InvalidOperationException ? ex.Message : "Couldn't connect to that device. Check the address and try again.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void Dismiss()
    {
        if (!IsBusy) _main.CloseOverlay(this);
    }
}

public sealed class ConfirmViewModel : ObservableObject, IDismissable
{
    readonly MainViewModel _main;

    public ConfirmViewModel(MainViewModel main, string title, string message, string confirmText, bool isDanger, Action onConfirm)
    {
        _main = main;
        Title = title;
        Message = message;
        ConfirmText = confirmText;
        IsDanger = isDanger;
        ConfirmCommand = new RelayCommand(() =>
        {
            _main.CloseOverlay(this);
            onConfirm();
        });
        CancelCommand = new RelayCommand(Dismiss);
    }

    public string Title { get; }

    public string Message { get; }

    public string ConfirmText { get; }

    public bool IsDanger { get; }

    public ICommand ConfirmCommand { get; }

    public ICommand CancelCommand { get; }

    public void Dismiss() => _main.CloseOverlay(this);
}

/// <summary>Asks which paired device should receive the files.</summary>
public sealed class SendTargetViewModel : ObservableObject, IDismissable
{
    readonly MainViewModel _main;
    readonly IReadOnlyList<string> _paths;

    public SendTargetViewModel(MainViewModel main, IReadOnlyList<string> paths, IReadOnlyList<DeviceItemViewModel> devices)
    {
        _main = main;
        _paths = paths;
        Devices = devices;
        Title = paths.Count == 1 ? $"Send \"{Path.GetFileName(Path.TrimEndingDirectorySeparator(paths[0]))}\" to…" : $"Send {paths.Count} items to…";
        ChooseCommand = new RelayCommand(parameter =>
        {
            if (parameter is not DeviceItemViewModel device) return;
            _main.CloseOverlay(this);
            _ = _main.SendAsync(_paths, device.Id);
        });
        CancelCommand = new RelayCommand(Dismiss);
    }

    public string Title { get; }

    public IReadOnlyList<DeviceItemViewModel> Devices { get; }

    public ICommand ChooseCommand { get; }

    public ICommand CancelCommand { get; }

    public void Dismiss() => _main.CloseOverlay(this);
}
