using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CursorBridge.Protocol;

namespace CursorBridge.Core;

// Stable identity of this PC
public sealed class HostIdentity
{
    public required byte[] HostId { get; init; }
    public required string HostName { get; init; }

    public string HostIdHex => Hex.Encode(HostId);

    private sealed class Dto
    {
        public string HostId { get; set; } = "";
    }

    public static HostIdentity LoadOrCreate(string dataDirectory, string? displayName = null)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = Path.Combine(dataDirectory, "host.json");
        byte[]? id = null;
        if (File.Exists(path))
        {
            try
            {
                var dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(path));
                if (dto != null && dto.HostId.Length == ProtocolConstants.IdLength * 2) id = Hex.Decode(dto.HostId);
            }
            catch (Exception e) when (e is JsonException or FormatException)
            {
                id = null;
            }
        }
        if (id == null)
        {
            id = CryptoUtil.RandomBytes(ProtocolConstants.IdLength);
            AtomicFile.WriteAllText(path, JsonSerializer.Serialize(new Dto { HostId = Hex.Encode(id) }));
        }
        return new HostIdentity { HostId = id, HostName = displayName ?? Environment.MachineName };
    }
}

public sealed record PairedDevice(byte[] DeviceId, string DeviceName, byte[] Psk, DateTimeOffset PairedAt)
{
    public string DeviceIdHex => Hex.Encode(DeviceId);
}

// Paired phones with keys protected by DPAPI
[SupportedOSPlatform("windows")]
public sealed class PairedDeviceStore
{
    private static readonly byte[] Entropy = CryptoUtil.Utf8("CursorBridge.PairedDevice.v1");
    private readonly string _path;
    private readonly object _lock = new();
    private readonly Dictionary<string, PairedDevice> _devices = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Entry
    {
        [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("psk")] public string ProtectedPsk { get; set; } = "";
        [JsonPropertyName("pairedAt")] public DateTimeOffset PairedAt { get; set; }
    }

    public PairedDeviceStore(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "paired-devices.json");
        Load();
    }

    private void Load()
    {
        if (!File.Exists(_path)) return;
        List<Entry>? entries;
        try
        {
            entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(_path));
        }
        catch (JsonException)
        {
            return;
        }
        foreach (var e in entries ?? new List<Entry>())
        {
            try
            {
                var psk = ProtectedData.Unprotect(Convert.FromBase64String(e.ProtectedPsk), Entropy, DataProtectionScope.CurrentUser);
                var id = Hex.Decode(e.DeviceId);
                if (id.Length != ProtocolConstants.IdLength || psk.Length != ProtocolConstants.PskLength) continue;
                _devices[e.DeviceId] = new PairedDevice(id, e.Name, psk, e.PairedAt);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
            }
        }
    }

    private void Save()
    {
        var entries = _devices.Values.Select(d => new Entry
        {
            DeviceId = d.DeviceIdHex,
            Name = d.DeviceName,
            ProtectedPsk = Convert.ToBase64String(ProtectedData.Protect(d.Psk, Entropy, DataProtectionScope.CurrentUser)),
            PairedAt = d.PairedAt,
        }).ToList();
        AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
    }

    public PairedDevice? Find(byte[] deviceId)
    {
        lock (_lock) return _devices.GetValueOrDefault(Hex.Encode(deviceId));
    }

    public IReadOnlyList<PairedDevice> All()
    {
        lock (_lock) return _devices.Values.OrderBy(d => d.PairedAt).ToList();
    }

    public void Upsert(PairedDevice device)
    {
        lock (_lock)
        {
            _devices[device.DeviceIdHex] = device;
            Save();
        }
    }

    public bool Remove(byte[] deviceId)
    {
        lock (_lock)
        {
            var removed = _devices.Remove(Hex.Encode(deviceId));
            if (removed) Save();
            return removed;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _devices.Clear();
            Save();
        }
    }
}

// Writes files atomically
internal static class AtomicFile
{
    public static void WriteAllText(string path, string contents)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, contents);
        File.Move(tmp, path, overwrite: true);
    }
}
