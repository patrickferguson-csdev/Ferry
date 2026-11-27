using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using System.Windows.Threading;
using Ferry.Core;

namespace Ferry.App.ViewModels;

public sealed class DevicesViewModel : ObservableObject
{
    readonly MainViewModel _main;
    readonly IFerryService _service;
    readonly IAppHost _host;
    readonly Dictionary<string, DeviceItemViewModel> _items = new(StringComparer.Ordinal);
    readonly DispatcherTimer _scanTimer;
    LocalDeviceInfo? _local;
    bool _hasPaired;
    bool _hasNearby;
    bool _isScanning;

    public DevicesViewModel(MainViewModel main, IFerryService service, IAppHost host)
    {
        _main = main;
        _service = service;
        _host = host;
        _scanTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _scanTimer.Tick += (_, _) =>
        {
            _scanTimer.Stop();
            IsScanning = false;
        };

        AddByAddressCommand = new RelayCommand(() => _main.Overlay = new AddDeviceViewModel(_main, _service));
        RescanCommand = new RelayCommand(Rescan);
        CopyInstallerUrlCommand = new RelayCommand(() =>
        {
            if (_local?.InstallerUrl is not { } url) return;
            _host.CopyText(url);
            _main.ShowToast("Link copied. Open it in a browser on the other PC.");
        });
    }

    public ObservableCollection<DeviceItemViewModel> Paired { get; } = new();

    public ObservableCollection<DeviceItemViewModel> Nearby { get; } = new();

    public ICommand AddByAddressCommand { get; }

    public ICommand RescanCommand { get; }

    public ICommand CopyInstallerUrlCommand { get; }

    public string LocalName => _local?.Name ?? "";

    public string LocalDetails => _local is null ? "" : $"Device ID {_local.ShortId}  ·  Port {_local.Port}";

    public string LocalAddresses => _local is null || _local.Addresses.Count == 0
        ? "Not connected to a network"
        : string.Join("   ·   ", _local.Addresses);

    public string? InstallerUrl => _local?.InstallerUrl;

    public bool HasInstallerUrl => _local?.InstallerUrl is not null;

    public bool HasPaired
    {
        get => _hasPaired;
        private set => Set(ref _hasPaired, value);
    }

    public bool HasNearby
    {
        get => _hasNearby;
        private set => Set(ref _hasNearby, value);
    }

    public bool IsScanning
    {
        get => _isScanning;
        private set => Set(ref _isScanning, value);
    }

    void Rescan()
    {
        _service.Rescan();
        IsScanning = true;
        _scanTimer.Stop();
        _scanTimer.Start();
    }

    public void Update(IReadOnlyList<DeviceSnapshot> devices, LocalDeviceInfo local)
    {
        if (_local is null || _local.Name != local.Name || _local.Port != local.Port || _local.InstallerUrl != local.InstallerUrl ||
            !_local.Addresses.SequenceEqual(local.Addresses))
        {
            _local = local;
            OnPropertyChanged(nameof(LocalName));
            OnPropertyChanged(nameof(LocalDetails));
            OnPropertyChanged(nameof(LocalAddresses));
            OnPropertyChanged(nameof(InstallerUrl));
            OnPropertyChanged(nameof(HasInstallerUrl));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var device in devices)
        {
            seen.Add(device.Id);
            if (_items.TryGetValue(device.Id, out var item)) item.Update(device);
            else _items[device.Id] = new DeviceItemViewModel(device, _main, _service);
        }

        foreach (var id in _items.Keys.Where(id => !seen.Contains(id)).ToList()) _items.Remove(id);

        var paired = _items.Values.Where(d => d.IsPaired)
            .OrderByDescending(d => d.IsOnline).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var nearby = _items.Values.Where(d => !d.IsPaired).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        CollectionSync.Sync(Paired, paired);
        CollectionSync.Sync(Nearby, nearby);
        HasPaired = paired.Count > 0;
        HasNearby = nearby.Count > 0;
    }
}

public sealed class DeviceItemViewModel : ObservableObject
{
    readonly MainViewModel _main;
    readonly IFerryService _service;
    DeviceSnapshot _device;
    bool _isBusy;

    public DeviceItemViewModel(DeviceSnapshot device, MainViewModel main, IFerryService service)
    {
        _device = device;
        _main = main;
        _service = service;
        PairCommand = new RelayCommand(() => _ = PairAsync(), () => !IsBusy);
        SendFilesCommand = new RelayCommand(() => _ = _main.PickAndSendFilesAsync(Id));
        SendFolderCommand = new RelayCommand(() => _ = _main.PickAndSendFoldersAsync(Id));
        ForgetCommand = new RelayCommand(ConfirmForget);
    }

    public void Update(DeviceSnapshot device)
    {
        if (device == _device) return;
        _device = device;
        OnPropertyChanged(string.Empty);
    }

    public ICommand PairCommand { get; }

    public ICommand SendFilesCommand { get; }

    public ICommand SendFolderCommand { get; }

    public ICommand ForgetCommand { get; }

    public string Id => _device.Id;

    public string Name => _device.Name;

    public bool IsPaired => _device.IsPaired;

    public bool IsOnline => _device.IsOnline;

    public bool CanPair => _device.CanPair;

    public string? Problem => _device.Problem;

    public bool HasProblem => _device.Problem is not null;

    public string PairHint => $"Start pairing on {Name}";

    public string StatusText
    {
        get
        {
            if (!_device.IsPaired) return _device.Address is null ? "On your network" : $"On your network · {_device.Address}";
            if (_device.IsOnline) return _device.Address is null ? "Connected" : $"Connected · {_device.Address}";
            return $"Offline · {DescribeLastSeen(_device.LastSeenUtc)}";
        }
    }

    public bool AutoAccept
    {
        get => _device.AutoAccept;
        set
        {
            if (value == _device.AutoAccept) return;
            _device = _device with { AutoAccept = value };
            _service.SetAutoAccept(Id, value);
            OnPropertyChanged();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value)) CommandManager.InvalidateRequerySuggested();
        }
    }

    async Task PairAsync()
    {
        IsBusy = true;
        try
        {
            var session = await _service.PairAsync(Id);
            _main.ShowPairing(session);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or System.Net.Sockets.SocketException
                                       or System.Security.Authentication.AuthenticationException)
        {
            _main.ShowToast(ex is InvalidOperationException ? ex.Message : $"Couldn't reach {Name}. Make sure Ferry is open there and try again.", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    void ConfirmForget() => _main.ShowConfirmation(
        $"Remove {Name}?",
        $"This PC will stop trusting {Name}. Unfinished transfers with it are canceled, and you'll need to pair again to send files.",
        "Remove device",
        isDanger: true,
        () => _service.ForgetDevice(Id));

    static string DescribeLastSeen(DateTime? utc)
    {
        if (utc is null) return "not connected yet";
        var ago = DateTime.UtcNow - utc.Value;
        if (ago < TimeSpan.FromMinutes(1)) return "seen just now";
        if (ago < TimeSpan.FromHours(1)) return $"last seen {(int)ago.TotalMinutes} min ago";
        if (ago < TimeSpan.FromDays(1)) return $"last seen {(int)ago.TotalHours} h ago";
        return $"last seen {utc.Value.ToLocalTime().ToString("MMM d", CultureInfo.CurrentCulture)}";
    }
}
