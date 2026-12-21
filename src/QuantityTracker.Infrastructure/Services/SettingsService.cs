using System.Globalization;
using Microsoft.EntityFrameworkCore;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;

namespace QuantityTracker.Infrastructure.Services;

/// <summary>Settings stored as key/value rows in ApplicationSettings.</summary>
public sealed class SettingsService(IDbContextFactory<AppDbContext> factory, DbWriteQueue queue, AppEvents events) : ISettingsService
{
    public AppSettings Current { get; private set; } = new();
    public event Action<AppSettings>? Changed;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var kv = await db.ApplicationSettings.AsNoTracking().ToDictionaryAsync(x => x.Key, x => x.Value, ct);
        Current = FromDictionary(kv);
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        if (settings.MaxQuantity < 1) throw new DomainValidationException("Maximum quantity must be at least 1.");
        if (settings.RetentionDays < 0) throw new DomainValidationException("Retention days cannot be negative.");
        settings = settings with { TradeFields = TradeFields.NormalizeDefinitions(settings.TradeFields) };
        var kv = ToDictionary(settings);
        await queue.EnqueueAsync(async (db, c) =>
        {
            var existing = await db.ApplicationSettings.ToDictionaryAsync(x => x.Key, c);
            foreach (var (k, v) in kv)
            {
                if (existing.TryGetValue(k, out var row)) row.Value = v;
                else db.ApplicationSettings.Add(new AppSetting { Key = k, Value = v });
            }
            await db.SaveChangesAsync(c);
        }, ct);
        Current = settings;
        Changed?.Invoke(settings);
        events.PublishDataChanged("settings");
    }

    internal static Dictionary<string, string?> ToDictionary(AppSettings s) => new()
    {
        [nameof(AppSettings.MaxQuantity)] = s.MaxQuantity.ToString(CultureInfo.InvariantCulture),
        [nameof(AppSettings.AllowZero)] = s.AllowZero.ToString(),
        [nameof(AppSettings.Theme)] = s.Theme,
        [nameof(AppSettings.SoundsEnabled)] = s.SoundsEnabled.ToString(),
        [nameof(AppSettings.RetentionDays)] = s.RetentionDays.ToString(CultureInfo.InvariantCulture),
        [nameof(AppSettings.CsvExportDirectory)] = s.CsvExportDirectory,
        [nameof(AppSettings.BackupDirectory)] = s.BackupDirectory,
        [nameof(AppSettings.AutoStart)] = s.AutoStart.ToString(),
        [nameof(AppSettings.AutoAcceptSamePortReplacement)] = s.AutoAcceptSamePortReplacement.ToString(),
        [nameof(AppSettings.RejectEnabled)] = s.RejectEnabled.ToString(),
        [nameof(AppSettings.TradeFields)] = TradeFields.Serialize(s.TradeFields),
    };

    internal static AppSettings FromDictionary(IReadOnlyDictionary<string, string?> kv)
    {
        var d = new AppSettings();
        int Int(string k, int def) => kv.TryGetValue(k, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : def;
        bool Bool(string k, bool def) => kv.TryGetValue(k, out var v) && bool.TryParse(v, out var b) ? b : def;
        string? Str(string k, string? def) => kv.TryGetValue(k, out var v) ? (string.IsNullOrWhiteSpace(v) ? null : v) : def;
        return new AppSettings
        {
            MaxQuantity = Math.Max(1, Int(nameof(AppSettings.MaxQuantity), d.MaxQuantity)),
            AllowZero = Bool(nameof(AppSettings.AllowZero), d.AllowZero),
            Theme = Str(nameof(AppSettings.Theme), d.Theme) ?? d.Theme,
            SoundsEnabled = Bool(nameof(AppSettings.SoundsEnabled), d.SoundsEnabled),
            RetentionDays = Math.Max(0, Int(nameof(AppSettings.RetentionDays), d.RetentionDays)),
            CsvExportDirectory = Str(nameof(AppSettings.CsvExportDirectory), d.CsvExportDirectory),
            BackupDirectory = Str(nameof(AppSettings.BackupDirectory), d.BackupDirectory),
            AutoStart = Bool(nameof(AppSettings.AutoStart), d.AutoStart),
            AutoAcceptSamePortReplacement = Bool(nameof(AppSettings.AutoAcceptSamePortReplacement), d.AutoAcceptSamePortReplacement),
            RejectEnabled = Bool(nameof(AppSettings.RejectEnabled), d.RejectEnabled),
            TradeFields = TradeFields.ParseDefinitions(Str(nameof(AppSettings.TradeFields), null)),
        };
    }
}
