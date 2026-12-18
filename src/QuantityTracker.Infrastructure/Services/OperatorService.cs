using Microsoft.EntityFrameworkCore;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.Infrastructure.Repositories;

namespace QuantityTracker.Infrastructure.Services;

public sealed class OperatorService(IDbContextFactory<AppDbContext> factory, DbWriteQueue queue, AppEvents events, RuntimeContext context, IClock clock) : IOperatorService
{
    public async Task<IReadOnlyList<OperatorSummary>> GetOperatorsAsync(bool includeInactive = true, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var ops = await db.Operators.AsNoTracking().Where(o => includeInactive || o.IsActive).OrderBy(o => o.Name).ToListAsync(ct);
        var devices = await db.Devices.AsNoTracking().Where(d => !d.IsRetired && d.AssignedOperatorId != null)
            .Select(d => new { d.Id, d.LogicalDeviceId, OperatorId = d.AssignedOperatorId!.Value }).ToListAsync(ct);
        var totals = await db.Submissions.AsNoTracking().Where(s => s.OperatorId != null)
            .GroupBy(s => s.OperatorId!.Value)
            .Select(g => new
            {
                Id = g.Key,
                Count = g.Count(),
                Qty = g.Sum(x => (long)x.Quantity),
                Pending = g.Sum(x => x.Status == SubmissionStatus.Pending ? (long)x.Quantity : 0L),
            })
            .ToListAsync(ct);

        return ops.Select(o =>
        {
            var d = devices.FirstOrDefault(x => x.OperatorId == o.Id);
            var t = totals.FirstOrDefault(x => x.Id == o.Id);
            return new OperatorSummary(o, d?.Id, d?.LogicalDeviceId, t?.Count ?? 0, t?.Qty ?? 0, t?.Pending ?? 0);
        }).ToList();
    }

    public async Task<Operator> AddAsync(string employeeCode, string name, string location, CancellationToken ct = default)
    {
        Validate(employeeCode, name);
        var op = await queue.EnqueueAsync(async (db, c) =>
        {
            var code = employeeCode.Trim();
            if (await db.Operators.AnyAsync(o => o.EmployeeCode == code, c))
                throw new DomainValidationException($"Employee code '{code}' already exists.");
            var now = clock.UtcNow;
            var o = new Operator { EmployeeCode = code, Name = name.Trim(), Location = location?.Trim() ?? "", IsActive = true, CreatedAt = now, UpdatedAt = now };
            db.Operators.Add(o);
            await db.SaveChangesAsync(c);
            db.AuditLog.Add(new AuditEntry { TimestampUtc = now, User = context.UserName, Action = "OperatorAdded", EntityType = "Operator", EntityId = o.Id.ToString(), Details = $"{o.EmployeeCode} {o.Name}" });
            await db.SaveChangesAsync(c);
            return o;
        }, ct);
        events.PublishDataChanged("operators");
        return op;
    }

    public async Task UpdateAsync(int id, string employeeCode, string name, string location, CancellationToken ct = default)
    {
        Validate(employeeCode, name);
        await queue.EnqueueAsync(async (db, c) =>
        {
            var code = employeeCode.Trim();
            var o = await db.Operators.FirstOrDefaultAsync(x => x.Id == id, c) ?? throw new DomainValidationException("Operator not found.");
            if (await db.Operators.AnyAsync(x => x.Id != id && x.EmployeeCode == code, c))
                throw new DomainValidationException($"Employee code '{code}' already exists.");
            var before = $"{o.EmployeeCode}|{o.Name}|{o.Location}";
            o.EmployeeCode = code;
            o.Name = name.Trim();
            o.Location = location?.Trim() ?? "";
            o.UpdatedAt = clock.UtcNow;
            db.AuditLog.Add(new AuditEntry { TimestampUtc = o.UpdatedAt, User = context.UserName, Action = "OperatorUpdated", EntityType = "Operator", EntityId = id.ToString(), Details = $"Before: {before}" });
            await db.SaveChangesAsync(c);
        }, ct);
        events.PublishDataChanged("operators");
    }

    public async Task SetActiveAsync(int id, bool active, CancellationToken ct = default)
    {
        await queue.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var o = await db.Operators.FirstOrDefaultAsync(x => x.Id == id, c) ?? throw new DomainValidationException("Operator not found.");
            if (o.IsActive == active) return;
            if (!active)
            {
                // A deactivated operator keeps all history but releases their numpad.
                var devices = await db.Devices.Where(d => d.AssignedOperatorId == id && !d.IsRetired).ToListAsync(c);
                foreach (var d in devices) await DeviceRepository.AssignCoreAsync(db, d, null, context.UserName, c);
            }
            o.IsActive = active;
            o.UpdatedAt = clock.UtcNow;
            db.AuditLog.Add(new AuditEntry { TimestampUtc = o.UpdatedAt, User = context.UserName, Action = active ? "OperatorActivated" : "OperatorDeactivated", EntityType = "Operator", EntityId = id.ToString(), Details = o.Name });
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
        }, ct);
        events.PublishDataChanged("operators");
    }

    public async Task AssignDeviceAsync(int operatorId, int? deviceId, CancellationToken ct = default)
    {
        await queue.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            if (deviceId is null)
            {
                var current = await db.Devices.Where(d => d.AssignedOperatorId == operatorId && !d.IsRetired).ToListAsync(c);
                foreach (var d in current) await DeviceRepository.AssignCoreAsync(db, d, null, context.UserName, c);
            }
            else
            {
                var d = await db.Devices.FirstOrDefaultAsync(x => x.Id == deviceId && !x.IsRetired, c) ?? throw new DomainValidationException("Device not found.");
                await DeviceRepository.AssignCoreAsync(db, d, operatorId, context.UserName, c);
            }
            await tx.CommitAsync(c);
        }, ct);
        events.PublishDataChanged("operators");
    }

    private static void Validate(string code, string name)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new DomainValidationException("Employee code is required.");
        if (string.IsNullOrWhiteSpace(name)) throw new DomainValidationException("Name is required.");
        if (code.Trim().Length > 50) throw new DomainValidationException("Employee code is too long (max 50).");
        if (name.Trim().Length > 100) throw new DomainValidationException("Name is too long (max 100).");
    }
}
