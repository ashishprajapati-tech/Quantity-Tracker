using System.Text.Json;

namespace QuantityTracker.Infrastructure.Central;

/// <summary>
/// Where an admin PC signs in (WP08): the central server's address and the Google sign-in client of the desktop app.
/// The client secret is held encrypted with <see cref="ISecretProtector"/>; it is never written in plain text.
/// </summary>
public sealed record AdminConnectionConfig(string ServerUrl, string ClientId, string? ProtectedClientSecret);

public sealed class AdminConnectionStore(string path, ISecretProtector protector)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private AdminConnectionConfig? _current;
    private bool _loaded;

    public string Path { get; } = path;

    public AdminConnectionConfig? Current
    {
        get
        {
            if (!_loaded)
            {
                _current = File.Exists(Path) ? JsonSerializer.Deserialize<AdminConnectionConfig>(File.ReadAllText(Path), Json) : null;
                _loaded = true;
            }
            return _current;
        }
    }

    public string? ClientSecret => Current?.ProtectedClientSecret is { } p ? protector.Unprotect(p) : null;

    /// <summary>Saves the settings. A null <paramref name="clientSecret"/> keeps the secret already saved; an empty one removes it.</summary>
    public AdminConnectionConfig Save(string serverUrl, string clientId, string? clientSecret)
    {
        var url = CentralSyncService.CheckServerUrl(serverUrl);
        if (string.IsNullOrWhiteSpace(clientId)) throw new QuantityTracker.Core.Models.DomainValidationException("Enter the Google sign-in client ID.");
        var secret = clientSecret switch
        {
            null => Current?.ProtectedClientSecret,
            "" => null,
            _ => protector.Protect(clientSecret.Trim()),
        };
        var config = new AdminConnectionConfig(url, clientId.Trim(), secret);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var temp = Path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(config, Json));
        File.Move(temp, Path, overwrite: true);
        _current = config;
        _loaded = true;
        return config;
    }
}
