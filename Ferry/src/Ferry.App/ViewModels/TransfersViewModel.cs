using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using Ferry.App.Controls;
using Ferry.Core;

namespace Ferry.App.ViewModels;

public sealed class TransfersViewModel : ObservableObject
{
    const int MaxFinishedShown = 100;

    readonly MainViewModel _main;
    readonly IFerryService _service;
    readonly IAppHost _host;
    readonly Dictionary<Guid, TransferItemViewModel> _items = new();
    double[] _downloadHistory = new double[60];
    double[] _uploadHistory = new double[60];
    string _downloadSpeedText = "0 B/s";
    string _uploadSpeedText = "0 B/s";
    string _chartCaption = "Last minute";
    string? _activeBadge;
    bool _hasRequests;
    bool _hasActive;
    bool _hasFinished;
    bool _isEmpty = true;

    public TransfersViewModel(MainViewModel main, IFerryService service, IAppHost host)
    {
        _main = main;
        _service = service;
        _host = host;
        SendFilesCommand = new RelayCommand(() => _ = _main.PickAndSendFilesAsync());
        SendFolderCommand = new RelayCommand(() => _ = _main.PickAndSendFoldersAsync());
        ClearFinishedCommand = new RelayCommand(() => _service.ClearFinishedTransfers());
    }

    public ObservableCollection<TransferItemViewModel> Requests { get; } = new();

    public ObservableCollection<TransferItemViewModel> Active { get; } = new();

    public ObservableCollection<TransferItemViewModel> Finished { get; } = new();

    public ICommand SendFilesCommand { get; }

    public ICommand SendFolderCommand { get; }

    public ICommand ClearFinishedCommand { get; }

    public IReadOnlyList<double> DownloadHistory => _downloadHistory;

    public IReadOnlyList<double> UploadHistory => _uploadHistory;

    public string DownloadSpeedText
    {
        get => _downloadSpeedText;
        private set => Set(ref _downloadSpeedText, value);
    }

    public string UploadSpeedText
    {
        get => _uploadSpeedText;
        private set => Set(ref _uploadSpeedText, value);
    }

    public string ChartCaption
    {
        get => _chartCaption;
        private set => Set(ref _chartCaption, value);
    }

    /// <summary>Number shown next to "Transfers" in the sidebar.</summary>
    public string? ActiveBadge
    {
        get => _activeBadge;
        private set => Set(ref _activeBadge, value);
    }

    public bool HasRequests
    {
        get => _hasRequests;
        private set => Set(ref _hasRequests, value);
    }

    public bool HasActive
    {
        get => _hasActive;
        private set => Set(ref _hasActive, value);
    }

    public bool HasFinished
    {
        get => _hasFinished;
        private set => Set(ref _hasFinished, value);
    }

    public bool IsEmpty
    {
        get => _isEmpty;
        private set => Set(ref _isEmpty, value);
    }

    public void Update(IReadOnlyList<TransferSnapshot> snapshots, IReadOnlyList<ThroughputSample> history)
    {
        var seen = new HashSet<Guid>(snapshots.Count);
        foreach (var snapshot in snapshots)
        {
            seen.Add(snapshot.Id);
            if (_items.TryGetValue(snapshot.Id, out var item)) item.Update(snapshot);
            else _items[snapshot.Id] = new TransferItemViewModel(snapshot, _main, _service, _host);
        }

        foreach (var id in _items.Keys.Where(id => !seen.Contains(id)).ToList()) _items.Remove(id);

        var requests = _items.Values.Where(i => i.State == TransferState.AwaitingApproval).OrderByDescending(i => i.CreatedUtc).ToList();
        var active = _items.Values.Where(i => !i.IsFinal && i.State != TransferState.AwaitingApproval).OrderByDescending(i => i.CreatedUtc).ToList();
        var finished = _items.Values.Where(i => i.IsFinal).OrderByDescending(i => i.FinishedUtc ?? i.CreatedUtc).Take(MaxFinishedShown).ToList();

        CollectionSync.Sync(Requests, requests);
        CollectionSync.Sync(Active, active);
        CollectionSync.Sync(Finished, finished);

        HasRequests = requests.Count > 0;
        HasActive = active.Count > 0;
        HasFinished = finished.Count > 0;
        IsEmpty = _items.Count == 0;
        var busy = requests.Count + active.Count;
        ActiveBadge = busy > 0 ? busy.ToString(CultureInfo.CurrentCulture) : null;

        var down = history.Select(h => h.DownloadBytesPerSecond).ToArray();
        var up = history.Select(h => h.UploadBytesPerSecond).ToArray();
        if (!down.AsSpan().SequenceEqual(_downloadHistory))
        {
            _downloadHistory = down;
            OnPropertyChanged(nameof(DownloadHistory));
        }

        if (!up.AsSpan().SequenceEqual(_uploadHistory))
        {
            _uploadHistory = up;
            OnPropertyChanged(nameof(UploadHistory));
        }

        var latest = history.Count > 0 ? history[^1] : default;
        DownloadSpeedText = Formatting.Speed(latest.DownloadBytesPerSecond);
        UploadSpeedText = Formatting.Speed(latest.UploadBytesPerSecond);
        var peak = Math.Max(down.DefaultIfEmpty().Max(), up.DefaultIfEmpty().Max());
        ChartCaption = peak >= 1024 ? $"Last minute · peak {Formatting.Speed(peak)}" : "Last minute";
    }
}

public sealed class TransferItemViewModel : ObservableObject
{
    readonly MainViewModel _main;
    readonly IFerryService _service;
    readonly IAppHost _host;
    TransferSnapshot _snapshot;

    public TransferItemViewModel(TransferSnapshot snapshot, MainViewModel main, IFerryService service, IAppHost host)
    {
        _snapshot = snapshot;
        _main = main;
        _service = service;
        _host = host;
        PauseCommand = new RelayCommand(() => _service.PauseTransfer(Id));
        ResumeCommand = new RelayCommand(() => _service.ResumeTransfer(Id));
        CancelCommand = new RelayCommand(Cancel);
        AcceptCommand = new RelayCommand(() => _service.AcceptTransfer(Id));
        DeclineCommand = new RelayCommand(() => _service.DeclineTransfer(Id));
        OpenCommand = new RelayCommand(() =>
        {
            if (_snapshot.LocalPath is { } path) _host.Reveal(path);
        });
        RemoveCommand = new RelayCommand(() => _service.RemoveTransfer(Id));
    }

    public void Update(TransferSnapshot snapshot)
    {
        if (snapshot == _snapshot) return;
        _snapshot = snapshot;
        OnPropertyChanged(string.Empty);
    }

    public ICommand PauseCommand { get; }

    public ICommand ResumeCommand { get; }

    public ICommand CancelCommand { get; }

    public ICommand AcceptCommand { get; }

    public ICommand DeclineCommand { get; }

    public ICommand OpenCommand { get; }

    public ICommand RemoveCommand { get; }

    public Guid Id => _snapshot.Id;

    public TransferState State => _snapshot.State;

    public bool IsFinal => _snapshot.State.IsFinal();

    public DateTime CreatedUtc => _snapshot.CreatedUtc;

    public DateTime? FinishedUtc => _snapshot.FinishedUtc;

    public string Name => _snapshot.Name;

    public string PeerName => _snapshot.PeerName;

    public bool IsIncoming => _snapshot.Direction == TransferDirection.Incoming;

    public string KindGlyph => _snapshot.IsFolder ? Glyphs.Folder : _snapshot.FileCount > 1 ? Glyphs.Copy : Glyphs.Document;

    public string DirectionGlyph => IsIncoming ? Glyphs.ArrowDown : Glyphs.ArrowUp;

    public double Progress => _snapshot.TotalBytes > 0
        ? Math.Clamp((double)_snapshot.BytesDone / _snapshot.TotalBytes, 0, 1)
        : _snapshot.State is TransferState.Completed or TransferState.Finishing ? 1 : 0;

    public bool IsIndeterminate => _snapshot.State == TransferState.Finishing;

    public string PercentText => _snapshot.State switch
    {
        TransferState.Finishing => "100%",
        TransferState.Transferring or TransferState.Paused or TransferState.WaitingForDevice or TransferState.AwaitingAcceptance =>
            $"{Math.Floor(Progress * 100).ToString(CultureInfo.CurrentCulture)}%",
        _ => "",
    };

    /// <summary>Colour family for the progress bar and status badge: Accent, Muted, Success, Danger or Neutral.</summary>
    public string Tone => _snapshot.State switch
    {
        TransferState.Transferring => "Accent",
        TransferState.Finishing or TransferState.Completed => "Success",
        TransferState.Paused or TransferState.WaitingForDevice or TransferState.AwaitingAcceptance => "Muted",
        TransferState.Failed => "Danger",
        _ => "Neutral",
    };

    public string PeerLine
    {
        get
        {
            var who = IsIncoming ? $"From {PeerName}" : $"To {PeerName}";
            return _snapshot.FileCount == 1 ? who : $"{who} · {_snapshot.FileCount:N0} files";
        }
    }

    public string StatusLine
    {
        get
        {
            var done = Formatting.Bytes(_snapshot.BytesDone);
            var total = Formatting.Bytes(_snapshot.TotalBytes);
            return _snapshot.State switch
            {
                TransferState.Transferring when _snapshot.BytesPerSecond > 0 =>
                    $"{done} of {total} · {Formatting.Speed(_snapshot.BytesPerSecond)}" +
                    (_snapshot.TimeRemaining is { } eta ? $" · {Formatting.Duration(eta)} left" : ""),
                TransferState.Transferring => $"{done} of {total}",
                TransferState.AwaitingAcceptance => $"Waiting for {PeerName} to accept",
                TransferState.WaitingForDevice => _snapshot.BytesDone == 0
                    ? $"Waiting for {PeerName} to come online"
                    : $"Waiting for {PeerName} to reconnect · {done} of {total}",
                TransferState.Paused => (_snapshot.PausedByPeer ? $"Paused on {PeerName}" : "Paused") + $" · {done} of {total}",
                TransferState.Finishing => IsIncoming ? "Verifying and saving…" : $"Finishing up on {PeerName}…",
                _ => "",
            };
        }
    }

    public string SizeText => Formatting.Bytes(_snapshot.TotalBytes);

    public string RequestSummary =>
        $"{SizeText} · {(_snapshot.FileCount == 1 ? "1 file" : $"{_snapshot.FileCount:N0} files")}";

    public string StateBadge => _snapshot.State switch
    {
        TransferState.Completed => "Completed",
        TransferState.Failed => "Failed",
        TransferState.Canceled => "Canceled",
        TransferState.Declined => "Declined",
        _ => "",
    };

    public string FinishedLine
    {
        get
        {
            var when = FormatWhen(_snapshot.FinishedUtc ?? _snapshot.CreatedUtc);
            return _snapshot.State switch
            {
                TransferState.Completed => $"{(IsIncoming ? "Received from" : "Sent to")} {PeerName} · {SizeText} · {when}",
                TransferState.Failed => _snapshot.Error ?? "The transfer failed.",
                TransferState.Declined => $"{_snapshot.Error ?? (IsIncoming ? "You declined this transfer." : $"{PeerName} declined.")} · {when}",
                TransferState.Canceled => $"{_snapshot.Error ?? "Canceled"} · {when}",
                _ => when,
            };
        }
    }

    public bool CanPause => _snapshot.State is TransferState.Transferring or TransferState.WaitingForDevice or TransferState.AwaitingAcceptance;

    public bool CanResume => _snapshot.State == TransferState.Paused;

    public bool CanCancel => !IsFinal && _snapshot.State != TransferState.AwaitingApproval && !(IsIncoming && _snapshot.State == TransferState.Finishing);

    public bool CanOpen => _snapshot.State == TransferState.Completed && !string.IsNullOrEmpty(_snapshot.LocalPath);

    public string OpenToolTip => IsIncoming ? "Show in folder" : "Show the original";

    void Cancel()
    {
        if (_snapshot.BytesDone == 0)
        {
            _service.CancelTransfer(Id);
            return;
        }

        _main.ShowConfirmation(
            "Cancel this transfer?",
            IsIncoming
                ? $"The part of \"{Name}\" received so far will be deleted. {PeerName} will be told the transfer was canceled."
                : $"\"{Name}\" will stop sending, and {PeerName} will delete what it received so far.",
            "Cancel transfer",
            isDanger: true,
            () => _service.CancelTransfer(Id));
    }

    internal static string FormatWhen(DateTime utc)
    {
        var local = utc.ToLocalTime();
        var time = local.ToString("t", CultureInfo.CurrentCulture);
        if (local.Date == DateTime.Today) return $"Today, {time}";
        if (local.Date == DateTime.Today.AddDays(-1)) return $"Yesterday, {time}";
        return $"{local.ToString("MMM d", CultureInfo.CurrentCulture)}, {time}";
    }
}
