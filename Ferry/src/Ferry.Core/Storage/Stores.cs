using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Ferry.Core.Protocol;
using Ferry.Core.Transfers;

namespace Ferry.Core.Storage;

internal static class JsonFile
{
    public static T? Read<T>(string path, JsonTypeInfo<T> typeInfo) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            return JsonSerializer.Deserialize(stream, typeInfo);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not read {Path.GetFileName(path)}.", ex);
            return null;
        }
    }

    /// <summary>Writes to a temporary file, flushes it to disk, then atomically replaces the target.</summary>
    public static void Write<T>(string path, T value, JsonTypeInfo<T> typeInfo)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
        {
            JsonSerializer.Serialize(stream, value, typeInfo);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }
}

internal sealed class TrustedDevice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool AutoAccept { get; set; } = true;
    public DateTime PairedUtc { get; set; }
    public DateTime? LastSeenUtc { get; set; }

    /// <summary>Recently working addresses, most recent first.</summary>
    public List<string> Endpoints { get; set; } = new();

    public TrustedDevice Clone() => new()
    {
        Id = Id,
        Name = Name,
        AutoAccept = AutoAccept,
        PairedUtc = PairedUtc,
        LastSeenUtc = LastSeenUtc,
        Endpoints = new List<string>(Endpoints),
    };
}

internal sealed class DeviceStoreData
{
    public List<TrustedDevice> Devices { get; set; } = new();
}

/// <summary>The devices this device has paired with, keyed by certificate fingerprint.</summary>
internal sealed class DeviceStore
{
    const int MaxEndpoints = 4;

    readonly string? _path;
    readonly object _gate = new();
    readonly Dictionary<string, TrustedDevice> _devices = new(StringComparer.Ordinal);

    public DeviceStore(string? path)
    {
        _path = path;
        if (path is null) return;
        var data = JsonFile.Read(path, FerryStorageJson.Default.DeviceStoreData);
        if (data is null) return;
        foreach (var device in data.Devices)
        {
            if (device.Id.Length == 64 && device.Id.All(char.IsAsciiHexDigitLower)) _devices[device.Id] = device;
        }
    }

    public bool IsTrusted(string id)
    {
        lock (_gate) return _devices.ContainsKey(id);
    }

    public TrustedDevice? Get(string id)
    {
        lock (_gate) return _devices.TryGetValue(id, out var device) ? device.Clone() : null;
    }

    public IReadOnlyList<TrustedDevice> GetAll()
    {
        lock (_gate) return _devices.Values.Select(d => d.Clone()).ToList();
    }

    public void AddOrUpdate(string id, string name, IPEndPoint? endPoint)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(id, out var device))
            {
                device = new TrustedDevice { Id = id, PairedUtc = DateTime.UtcNow };
                _devices[id] = device;
            }

            device.Name = name;
            device.LastSeenUtc = DateTime.UtcNow;
            if (endPoint is not null) AddEndpoint(device, endPoint);
            Save();
        }
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            if (!_devices.Remove(id)) return false;
            Save();
            return true;
        }
    }

    public void SetAutoAccept(string id, bool autoAccept)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(id, out var device) || device.AutoAccept == autoAccept) return;
            device.AutoAccept = autoAccept;
            Save();
        }
    }

    public void SetName(string id, string name)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(id, out var device) || device.Name == name) return;
            device.Name = name;
            Save();
        }
    }

    public void RecordEndpoint(string id, IPEndPoint endPoint)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(id, out var device)) return;
            var text = endPoint.ToString();
            if (device.Endpoints.Count > 0 && device.Endpoints[0] == text) return;
            AddEndpoint(device, endPoint);
            Save();
        }
    }

    public void MarkSeen(string id)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(id, out var device)) return;
            device.LastSeenUtc = DateTime.UtcNow;
            Save();
        }
    }

    static void AddEndpoint(TrustedDevice device, IPEndPoint endPoint)
    {
        var text = endPoint.ToString();
        device.Endpoints.Remove(text);
        device.Endpoints.Insert(0, text);
        if (device.Endpoints.Count > MaxEndpoints) device.Endpoints.RemoveRange(MaxEndpoints, device.Endpoints.Count - MaxEndpoints);
    }

    void Save()
    {
        if (_path is null) return;
        try
        {
            JsonFile.Write(_path, new DeviceStoreData { Devices = _devices.Values.ToList() }, FerryStorageJson.Default.DeviceStoreData);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Could not save paired devices.", ex);
        }
    }
}

/// <summary>Small, frequently updated state for one transfer.</summary>
internal sealed class TransferRecord
{
    public Guid Id { get; set; }
    public TransferDirection Direction { get; set; }
    public TransferState State { get; set; }
    public bool Paused { get; set; }
    public bool PausedByPeer { get; set; }
    public string PeerId { get; set; } = "";
    public string PeerName { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsFolder { get; set; }
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
    public long BytesDone { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }

    /// <summary>Outgoing: the first selected item. Incoming: where the received items ended up.</summary>
    public string? LocalPath { get; set; }

    public string? DownloadDirectory { get; set; }
    public string? StagingDirectory { get; set; }

    /// <summary>Incoming: base64 bitfield of verified pieces already on disk.</summary>
    public string? Have { get; set; }
}

/// <summary>The large, immutable part of a transfer, written once.</summary>
internal sealed class TransferPayload
{
    public TransferManifest Manifest { get; set; } = new();

    /// <summary>Outgoing only: absolute source path for each manifest file, by index.</summary>
    public List<string>? Sources { get; set; }
}

internal sealed class TransferStore
{
    readonly string? _directory;
    readonly object _gate = new();

    public TransferStore(string? directory)
    {
        _directory = directory;
        if (directory is not null) Directory.CreateDirectory(directory);
    }

    string RecordPath(Guid id) => Path.Combine(_directory!, id.ToString("N") + ".json");

    string PayloadPath(Guid id) => Path.Combine(_directory!, id.ToString("N") + ".payload.json");

    public IReadOnlyList<TransferRecord> LoadRecords()
    {
        if (_directory is null) return [];
        var records = new List<TransferRecord>();
        foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
        {
            if (file.EndsWith(".payload.json", StringComparison.OrdinalIgnoreCase)) continue;
            var record = JsonFile.Read(file, FerryStorageJson.Default.TransferRecord);
            if (record is not null && record.Id != Guid.Empty) records.Add(record);
        }

        return records;
    }

    public TransferPayload? LoadPayload(Guid id) =>
        _directory is null ? null : JsonFile.Read(PayloadPath(id), FerryJson.Default.TransferPayload);

    public void SaveRecord(TransferRecord record)
    {
        if (_directory is null) return;
        lock (_gate)
        {
            try
            {
                JsonFile.Write(RecordPath(record.Id), record, FerryStorageJson.Default.TransferRecord);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Could not save transfer state for {record.Name}.", ex);
            }
        }
    }

    public void SavePayload(Guid id, TransferPayload payload)
    {
        if (_directory is null) return;
        lock (_gate)
        {
            JsonFile.Write(PayloadPath(id), payload, FerryJson.Default.TransferPayload);
        }
    }

    public void DeletePayload(Guid id)
    {
        if (_directory is null) return;
        TryDelete(PayloadPath(id));
    }

    public void Delete(Guid id)
    {
        if (_directory is null) return;
        TryDelete(RecordPath(id));
        TryDelete(PayloadPath(id));
    }

    void TryDelete(string path)
    {
        lock (_gate)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Could not delete {Path.GetFileName(path)}.", ex);
            }
        }
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FerrySettings))]
[JsonSerializable(typeof(DeviceStoreData))]
[JsonSerializable(typeof(TransferRecord))]
internal sealed partial class FerryStorageJson : JsonSerializerContext
{
}
