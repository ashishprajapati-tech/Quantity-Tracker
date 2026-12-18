using Microsoft.EntityFrameworkCore;
using QuantityTracker.Core.Devices;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;

namespace QuantityTracker.Infrastructure.Repositories;

public sealed class DeviceRepository(IDbContextFactory<AppDbContext> factory, DbWriteQueue queue, IClock clock) : IDeviceRepository
{
    public async Task<IReadOnlyList<Device>> GetAllAsync(bool includeRetired = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Devices.AsNoTracking().Include(d => d.AssignedOperator)
            .Where(d => includeRetired || !d.IsRetired)
            .OrderBy(d => d.LogicalDeviceId)
            .ToListAsync(ct);
    }

    public Task<Device> AddAsync(Device device, int? operatorId, string user, CancellationToken ct = default) =>
        queue.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            await EnsureUniqueAsync(db, device, c);
            var now = clock.UtcNow;
            device.Id = 0;
            device.AssignedOperator = null;
            device.AssignedOperatorId = null;
            device.CreatedAt = now;
            device.UpdatedAt = now;
            device.IsRetired = false;
            db.Devices.Add(device);
            await db.SaveChangesAsync(c);

            db.DeviceEvents.Add(new DeviceEvent
            {
                DeviceId = device.Id,
                EventType = DeviceEventType.Registered,
                TimestampUtc = now,
                Details = $"Registered as {device.LogicalDeviceId} ({device.BindingMode}) by {user}. Location={device.UsbLocationPath ?? "n/a"}; VID:PID={device.VendorId}:{device.ProductId}; Serial={device.SerialNumber ?? "n/a"}",
            });
            Audit(db, user, "DeviceRegistered", device.Id, device.LogicalDeviceId);
            await db.SaveChangesAsync(c);

            if (operatorId is not null) await AssignCoreAsync(db, device, operatorId, user, c);
            await tx.CommitAsync(c);
            return device;
        }, ct);

    public Task UpdateLabelsAsync(int deviceId, string logicalDeviceId, string? friendlyName, string? location, string? hubLabel, string? portLabel,
        BindingMode bindingMode, string user, CancellationToken ct = default) =>
        queue.EnqueueAsync(async (db, c) =>
        {
            var d = await db.Devices.FirstOrDefaultAsync(x => x.Id == deviceId && !x.IsRetired, c)
                    ?? throw new DomainValidationException("Device not found.");
            if (!string.Equals(d.LogicalDeviceId, logicalDeviceId, StringComparison.OrdinalIgnoreCase) &&
                await db.Devices.AnyAsync(x => x.Id != deviceId && !x.IsRetired && x.LogicalDeviceId == logicalDeviceId, c))
                throw new DomainValidationException($"Device ID '{logicalDeviceId}' is already in use.");

            var before = $"{d.LogicalDeviceId}|{d.FriendlyName}|{d.Location}|{d.HubLabel}|{d.PortLabel}|{d.BindingMode}";
            d.LogicalDeviceId = logicalDeviceId;
            d.FriendlyName = friendlyName;
            d.Location = location;
            d.HubLabel = hubLabel;
            d.PortLabel = portLabel;
            d.BindingMode = bindingMode;
            d.UpdatedAt = clock.UtcNow;
            db.DeviceEvents.Add(new DeviceEvent { DeviceId = d.Id, EventType = DeviceEventType.Updated, TimestampUtc = d.UpdatedAt, Details = $"Updated by {user}. Before: {before}" });
            Audit(db, user, "DeviceUpdated", d.Id, before);
            await db.SaveChangesAsync(c);
        }, ct);

    public Task AssignOperatorAsync(int deviceId, int? operatorId, string user, CancellationToken ct = default) =>
        queue.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var d = await db.Devices.FirstOrDefaultAsync(x => x.Id == deviceId && !x.IsRetired, c)
                    ?? throw new DomainValidationException("Device not found.");
            await AssignCoreAsync(db, d, operatorId, user, c);
            await tx.CommitAsync(c);
        }, ct);

    /// <summary>
    /// One device ↔ one operator. Assigning closes the previous assignment rows (history is never deleted) and
    /// unassigns the operator from any other device first, so the unique index can never be violated.
    /// </summary>
    internal static async Task AssignCoreAsync(AppDbContext db, Device device, int? operatorId, string user, CancellationToken ct)
    {
        if (device.AssignedOperatorId == operatorId) return;
        var now = DateTime.UtcNow;

        Operator? op = null;
        if (operatorId is not null)
        {
            op = await db.Operators.FirstOrDefaultAsync(o => o.Id == operatorId, ct) ?? throw new DomainValidationException("Operator not found.");
            if (!op.IsActive) throw new DomainValidationException($"Operator '{op.Name}' is inactive.");

            var others = await db.Devices.Where(x => x.AssignedOperatorId == operatorId && x.Id != device.Id && !x.IsRetired).ToListAsync(ct);
            foreach (var other in others)
            {
                other.AssignedOperatorId = null;
                other.UpdatedAt = now;
                await CloseAssignmentsAsync(db, other.Id, now, ct);
                db.DeviceEvents.Add(new DeviceEvent { DeviceId = other.Id, EventType = DeviceEventType.OperatorUnassigned, TimestampUtc = now, Details = $"{op.Name} moved to {device.LogicalDeviceId} by {user}" });
            }
            await db.SaveChangesAsync(ct);
        }

        await CloseAssignmentsAsync(db, device.Id, now, ct);
        var previous = device.AssignedOperatorId;
        device.AssignedOperatorId = operatorId;
        device.UpdatedAt = now;
        if (op is not null)
        {
            db.DeviceAssignments.Add(new DeviceAssignment
            {
                DeviceId = device.Id,
                OperatorId = op.Id,
                OperatorNameSnapshot = op.Name,
                LogicalDeviceIdSnapshot = device.LogicalDeviceId,
                FromUtc = now,
                ChangedBy = user,
            });
        }
        db.DeviceEvents.Add(new DeviceEvent
        {
            DeviceId = device.Id,
            EventType = op is null ? DeviceEventType.OperatorUnassigned : DeviceEventType.OperatorAssigned,
            TimestampUtc = now,
            Details = op is null ? $"Operator #{previous} unassigned by {user}" : $"Assigned to {op.Name} ({op.EmployeeCode}) by {user}",
        });
        Audit(db, user, op is null ? "OperatorUnassigned" : "OperatorAssigned", device.Id, op is null ? $"previous operator #{previous}" : $"{op.Name} ({op.EmployeeCode})");
        await db.SaveChangesAsync(ct);
    }

    private static async Task CloseAssignmentsAsync(AppDbContext db, int deviceId, DateTime now, CancellationToken ct)
    {
        var open = await db.DeviceAssignments.Where(a => a.DeviceId == deviceId && a.ToUtc == null).ToListAsync(ct);
        foreach (var a in open) a.ToUtc = now;
    }

    public Task UpdateIdentityAsync(int deviceId, HardwareIdentity identity, DeviceEventType? eventType, string? details, CancellationToken ct = default) =>
        queue.EnqueueAsync(async (db, c) =>
        {
            var d = await db.Devices.FirstOrDefaultAsync(x => x.Id == deviceId, c);
            if (d is null) return;
            if (identity.UsbLocationPath is not null &&
                !string.Equals(identity.UsbLocationPath, d.UsbLocationPath, StringComparison.OrdinalIgnoreCase) &&
                await db.Devices.AnyAsync(x => x.Id != deviceId && !x.IsRetired && x.UsbLocationPath == identity.UsbLocationPath, c))
                throw new DomainValidationException("Another registration already uses that USB port. Remove or rebind it first.");

            DeviceMatcher.ApplyIdentity(d, identity);
            d.UpdatedAt = clock.UtcNow;
            if (eventType is { } t)
                db.DeviceEvents.Add(new DeviceEvent { DeviceId = d.Id, EventType = t, TimestampUtc = d.UpdatedAt, Details = details });
            await db.SaveChangesAsync(c);
        }, ct);

    public Task SetConnectionStatusAsync(int deviceId, ConnectionStatus status, DateTime atUtc, string? details, CancellationToken ct = default) =>
        queue.EnqueueAsync(async (db, c) =>
        {
            var d = await db.Devices.FirstOrDefaultAsync(x => x.Id == deviceId, c);
            if (d is null || d.ConnectionStatus == status) return;
            var wasConnected = d.ConnectionStatus == ConnectionStatus.Connected;
            d.ConnectionStatus = status;
            if (status == ConnectionStatus.Connected || wasConnected) d.LastSeenAt = atUtc;
            var type = status switch
            {
                ConnectionStatus.Connected => DeviceEventType.Connected,
                ConnectionStatus.NeedsConfirmation => DeviceEventType.NeedsConfirmation,
                ConnectionStatus.Conflict => DeviceEventType.Conflict,
                _ => DeviceEventType.Disconnected,
            };
            db.DeviceEvents.Add(new DeviceEvent { DeviceId = d.Id, EventType = type, TimestampUtc = atUtc, Details = details });
            await db.SaveChangesAsync(c);
        }, ct);

    public Task RetireAsync(int deviceId, string user, CancellationToken ct = default) =>
        queue.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var d = await db.Devices.FirstOrDefaultAsync(x => x.Id == deviceId && !x.IsRetired, c)
                    ?? throw new DomainValidationException("Device not found.");
            if (d.AssignedOperatorId is not null) await AssignCoreAsync(db, d, null, user, c);
            d.IsRetired = true;
            d.ConnectionStatus = ConnectionStatus.Disconnected;
            d.UpdatedAt = clock.UtcNow;
            db.DeviceEvents.Add(new DeviceEvent { DeviceId = d.Id, EventType = DeviceEventType.Retired, TimestampUtc = d.UpdatedAt, Details = $"Removed by {user}" });
            Audit(db, user, "DeviceRetired", d.Id, d.LogicalDeviceId);
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
        }, ct);

    public Task AddEventAsync(int? deviceId, DeviceEventType type, string? details, CancellationToken ct = default) =>
        queue.EnqueueAsync(async (db, c) =>
        {
            db.DeviceEvents.Add(new DeviceEvent { DeviceId = deviceId, EventType = type, TimestampUtc = clock.UtcNow, Details = Truncate(details, 2000) });
            await db.SaveChangesAsync(c);
        }, ct);

    public async Task<IReadOnlyList<DeviceEvent>> GetRecentEventsAsync(int take, int? deviceId = null, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.DeviceEvents.AsNoTracking()
            .Where(e => deviceId == null || e.DeviceId == deviceId)
            .OrderByDescending(e => e.Id).Take(take).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DeviceAssignment>> GetAssignmentHistoryAsync(int? deviceId, int? operatorId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.DeviceAssignments.AsNoTracking()
            .Where(a => (deviceId == null || a.DeviceId == deviceId) && (operatorId == null || a.OperatorId == operatorId))
            .OrderByDescending(a => a.Id).ToListAsync(ct);
    }

    private static async Task EnsureUniqueAsync(AppDbContext db, Device d, CancellationToken ct)
    {
        var active = db.Devices.Where(x => !x.IsRetired);
        if (await active.AnyAsync(x => x.LogicalDeviceId == d.LogicalDeviceId, ct))
            throw new DomainValidationException($"Device ID '{d.LogicalDeviceId}' is already in use.");
        if (d.UsbLocationPath is not null)
        {
            var holder = await active.Where(x => x.UsbLocationPath == d.UsbLocationPath).Select(x => x.LogicalDeviceId).FirstOrDefaultAsync(ct);
            if (holder is not null) throw new DomainValidationException($"That USB port is already registered to {holder}.");
        }
        if (d.UsbDeviceInstanceId is not null)
        {
            var holder = await active.Where(x => x.UsbDeviceInstanceId == d.UsbDeviceInstanceId).Select(x => x.LogicalDeviceId).FirstOrDefaultAsync(ct);
            if (holder is not null) throw new DomainValidationException($"This numpad is already registered as {holder}.");
        }
        if (d.SerialNumber is not null)
        {
            var holder = await active.Where(x => x.SerialNumber == d.SerialNumber && x.VendorId == d.VendorId && x.ProductId == d.ProductId)
                .Select(x => x.LogicalDeviceId).FirstOrDefaultAsync(ct);
            if (holder is not null) throw new DomainValidationException($"A numpad with serial {d.SerialNumber} is already registered as {holder}.");
        }
    }

    private static void Audit(AppDbContext db, string user, string action, int id, string? details) =>
        db.AuditLog.Add(new AuditEntry { TimestampUtc = DateTime.UtcNow, User = user, Action = action, EntityType = "Device", EntityId = id.ToString(), Details = details });

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
