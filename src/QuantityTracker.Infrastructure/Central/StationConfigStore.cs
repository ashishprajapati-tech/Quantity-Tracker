using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuantityTracker.Core.Services;

namespace QuantityTracker.Infrastructure.Central;

/// <summary>This PC's station registration. The key is held encrypted (see <see cref="ISecretProtector"/>), never in plain text.</summary>
public sealed record StationConfig(string ServerUrl, int StationId, int RoomId, string RoomName, string ProtectedKey, DateTime RegisteredAtUtc);

/// <summary>Encrypts the station key at rest.</summary>
public interface ISecretProtector
{
    string Protect(string secret);
    string Unprotect(string protectedSecret);
}

/// <summary>Windows DPAPI, current-user scope: only this Windows account on this PC can read the key (spec: station keys).</summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] Entropy = "QuantityTracker.StationKey.v1"u8.ToArray();

    public string Protect(string secret) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser));

    public string Unprotect(string protectedSecret) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedSecret), Entropy, DataProtectionScope.CurrentUser));
}

/// <summary>Loads and saves <see cref="StationConfig"/> as a small JSON file next to the database.</summary>
public sealed class StationConfigStore(string path, ISecretProtector protector) : IStationMode
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private StationConfig? _current;
    private bool _loaded;

    public string Path { get; } = path;

    public StationConfig? Current
    {
        get
        {
            if (!_loaded)
            {
                _current = File.Exists(Path) ? JsonSerializer.Deserialize<StationConfig>(File.ReadAllText(Path), Json) : null;
                _loaded = true;
            }
            return _current;
        }
    }

    public bool IsStation => Current is not null;

    public string Key => protector.Unprotect(Current?.ProtectedKey ?? throw new InvalidOperationException("This PC is not registered as a station."));

    public void Save(string serverUrl, int stationId, int roomId, string roomName, string key, DateTime nowUtc)
    {
        var config = new StationConfig(serverUrl, stationId, roomId, roomName, protector.Protect(key), nowUtc);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var temp = Path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(config, Json));
        File.Move(temp, Path, overwrite: true);
        _current = config;
        _loaded = true;
    }

    /// <summary>Forgets the registration on this PC. New entries stay local; entries already waiting are still kept.</summary>
    public void Clear()
    {
        if (File.Exists(Path)) File.Delete(Path);
        _current = null;
        _loaded = true;
    }
}
