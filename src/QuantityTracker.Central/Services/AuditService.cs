using System.Text.Json;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Security;

namespace QuantityTracker.Central.Services;

/// <summary>Adds audit rows to the current unit of work, so a change and its audit row commit together or not at all.</summary>
public sealed class AuditService(CentralDbContext db, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void Add(Actor? actor, string action, string target, object? before, object? after, int? regionId) =>
        Add(actor?.Email ?? "system", actor?.Pc, action, target, before, after, regionId);

    public void Add(string actor, string? pc, string action, string target, object? before, object? after, int? regionId) =>
        db.AuditLog.Add(new AuditLog
        {
            AtUtc = clock.GetUtcNow().UtcDateTime,
            Actor = actor,
            Pc = pc,
            Action = action,
            Target = target.Length <= 200 ? target : target[..200],
            Before = before is null ? null : JsonSerializer.Serialize(before, Json),
            After = after is null ? null : JsonSerializer.Serialize(after, Json),
            RegionId = regionId,
        });
}
