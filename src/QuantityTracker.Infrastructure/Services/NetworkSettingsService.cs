using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;

namespace QuantityTracker.Infrastructure.Services;

/// <summary>Network-mode policy, stored as one JSON row in ApplicationSettings (missing fields take their defaults).</summary>
public sealed class NetworkSettingsService(IDbContextFactory<AppDbContext> factory, DbWriteQueue queue)
{
    public const string Key = "Network.Settings";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public NetworkSettings Current { get; private set; } = new();
    public event Action<NetworkSettings>? Changed;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.ApplicationSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == Key, ct);
        Current = Parse(row?.Value);
    }

    internal static NetworkSettings Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new NetworkSettings();
        try
        {
            var s = JsonSerializer.Deserialize<NetworkSettings>(json, Json) ?? new NetworkSettings();
            s.Validate();
            return s;
        }
        catch (Exception ex) when (ex is JsonException or DomainValidationException)
        {
            return new NetworkSettings(); // corrupt row: safe defaults rather than a server that cannot start
        }
    }

    public async Task SaveAsync(NetworkSettings settings, CancellationToken ct = default)
    {
        settings.Validate();
        var value = JsonSerializer.Serialize(settings, Json);
        await queue.EnqueueAsync(async (db, c) =>
        {
            var row = await db.ApplicationSettings.FirstOrDefaultAsync(x => x.Key == Key, c);
            if (row is null) db.ApplicationSettings.Add(new AppSetting { Key = Key, Value = value });
            else row.Value = value;
            await db.SaveChangesAsync(c);
        }, ct);
        Current = settings;
        Changed?.Invoke(settings);
    }
}
