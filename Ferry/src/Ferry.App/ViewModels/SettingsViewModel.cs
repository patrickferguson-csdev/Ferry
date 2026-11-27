using System.Globalization;
using System.Windows.Input;
using Ferry.Core;

namespace Ferry.App.ViewModels;

public sealed class SettingsViewModel : ObservableObject
{
    readonly MainViewModel _main;
    readonly IFerryService _service;
    readonly IAppHost _host;
    readonly int _runningPort;
    FerrySettings _settings;
    string _deviceName;
    string _portText;
    string? _portError;

    public SettingsViewModel(MainViewModel main, IFerryService service, IAppHost host)
    {
        _main = main;
        _service = service;
        _host = host;
        _settings = service.Settings;
        _deviceName = _settings.DeviceName;
        _portText = _settings.Port.ToString(CultureInfo.InvariantCulture);
        _runningPort = service.LocalDevice.Port;

        ChangeDownloadFolderCommand = new RelayCommand(ChangeDownloadFolder);
        OpenDownloadFolderCommand = new RelayCommand(() =>
        {
            Directory.CreateDirectory(_settings.DownloadDirectory);
            _host.Open(_settings.DownloadDirectory);
        });
        IncreaseStreamsCommand = new RelayCommand(() => ParallelStreams++, () => ParallelStreams < FerrySettings.MaxParallelStreams);
        DecreaseStreamsCommand = new RelayCommand(() => ParallelStreams--, () => ParallelStreams > 1);
        OpenDataFolderCommand = new RelayCommand(() => _host.Open(_host.DataDirectory));
        OpenLogsCommand = new RelayCommand(() =>
        {
            var logs = Path.Combine(_host.DataDirectory, "logs");
            Directory.CreateDirectory(logs);
            _host.Open(logs);
        });
    }

    public ICommand ChangeDownloadFolderCommand { get; }

    public ICommand OpenDownloadFolderCommand { get; }

    public ICommand IncreaseStreamsCommand { get; }

    public ICommand DecreaseStreamsCommand { get; }

    public ICommand OpenDataFolderCommand { get; }

    public ICommand OpenLogsCommand { get; }

    public string DeviceName
    {
        get => _deviceName;
        set
        {
            var clean = (value ?? "").Trim();
            if (clean.Length == 0)
            {
                // Put the current name back instead of saving an empty one.
                OnPropertyChanged();
                return;
            }

            if (!Set(ref _deviceName, clean)) return;
            Save(s => s.DeviceName = clean);
            _deviceName = _settings.DeviceName;
            OnPropertyChanged();
        }
    }

    public string DownloadDirectory => _settings.DownloadDirectory;

    public int ParallelStreams
    {
        get => _settings.ParallelStreams;
        set
        {
            var clamped = Math.Clamp(value, 1, FerrySettings.MaxParallelStreams);
            if (clamped == _settings.ParallelStreams) return;
            Save(s => s.ParallelStreams = clamped);
            OnPropertyChanged();
        }
    }

    public string PortText
    {
        get => _portText;
        set
        {
            _portText = value?.Trim() ?? "";
            if (int.TryParse(_portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1024 and <= 65535)
            {
                PortError = null;
                Save(s => s.Port = port);
            }
            else
            {
                PortError = "Enter a number between 1024 and 65535.";
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(PortNote));
        }
    }

    public string? PortError
    {
        get => _portError;
        private set => Set(ref _portError, value);
    }

    public string? PortNote => _settings.Port != _runningPort && PortError is null
        ? $"Restart Ferry to switch to port {_settings.Port}. It's using {_runningPort} right now."
        : null;

    public bool ShareInstaller
    {
        get => _settings.ShareInstaller;
        set
        {
            Save(s => s.ShareInstaller = value);
            OnPropertyChanged();
        }
    }

    public bool MinimizeToTray
    {
        get => _settings.MinimizeToTray;
        set
        {
            Save(s => s.MinimizeToTray = value);
            OnPropertyChanged();
        }
    }

    public bool NotifyOnComplete
    {
        get => _settings.NotifyOnComplete;
        set
        {
            Save(s => s.NotifyOnComplete = value);
            OnPropertyChanged();
        }
    }

    public bool MarkReceivedFiles
    {
        get => _settings.MarkReceivedFiles;
        set
        {
            Save(s => s.MarkReceivedFiles = value);
            OnPropertyChanged();
        }
    }

    public bool StartWithWindows
    {
        get => _host.StartWithWindows;
        set
        {
            try
            {
                _host.StartWithWindows = value;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                _main.ShowToast("Windows didn't allow Ferry to change its startup setting.", isError: true);
            }

            OnPropertyChanged();
        }
    }

    public bool IsSystemTheme
    {
        get => _settings.Theme == "System";
        set
        {
            if (value) SetTheme("System");
        }
    }

    public bool IsLightTheme
    {
        get => _settings.Theme == "Light";
        set
        {
            if (value) SetTheme("Light");
        }
    }

    public bool IsDarkTheme
    {
        get => _settings.Theme == "Dark";
        set
        {
            if (value) SetTheme("Dark");
        }
    }

    public string Version => $"Ferry {typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3)}";

    public string DeviceId => $"Device ID {_service.LocalDevice.ShortId}";

    void SetTheme(string theme)
    {
        if (_settings.Theme == theme) return;
        Save(s => s.Theme = theme);
        _host.ApplyTheme(theme);
        OnPropertyChanged(nameof(IsSystemTheme));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
    }

    void ChangeDownloadFolder()
    {
        var folder = _host.PickFolder("Choose where Ferry saves received files", _settings.DownloadDirectory);
        if (folder is null) return;
        Save(s => s.DownloadDirectory = folder);
        OnPropertyChanged(nameof(DownloadDirectory));
    }

    void Save(Action<FerrySettings> change)
    {
        var next = _service.Settings;
        change(next);
        _service.UpdateSettings(next);
        _settings = _service.Settings;
    }
}
