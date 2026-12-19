using Microsoft.EntityFrameworkCore;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.Infrastructure.Services;
using QuantityTracker.Server.Security;

namespace QuantityTracker.Server.Services;

/// <summary>
/// Administrative operations. Every change runs through the serialized writer, writes an AuditLog row with the acting
/// administrator, and ends affected operator sessions in the same transaction where the change invalidates them.
/// PINs are generated here, hashed before they reach the writer, and returned exactly once to the caller.
/// </summary>
public sealed class AdminService(
    IDbContextFactory<AppDbContext> factory,
    DbWriteQueue writer,
    NetworkSettingsService network,
    ISettingsService settings,
    OperatorSessionService sessions,
    QueueBroadcaster broadcaster,
    SecretHasher hasher,
    IClock clock,
    ILogger<AdminService> logger)
{
    // ------------------------------------------------------------------ rooms

    public async Task<IReadOnlyList<RoomDto>> RoomsAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var counts = await db.Operators.Where(o => o.RoomId != null).GroupBy(o => o.RoomId!.Value).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        return (await db.Rooms.AsNoTracking().OrderBy(r => r.Code).ToListAsync(ct))
            .Select(r => new RoomDto(r.Id, r.Code, r.Name, r.IsActive, counts.GetValueOrDefault(r.Id))).ToList();
    }

    public async Task<RoomDto> SaveRoomAsync(int? id, SaveRoomRequest req, string by, CancellationToken ct = default)
    {
        var code = (req.Code ?? "").Trim();
        var name = (req.Name ?? "").Trim();
        if (code.Length is < 1 or > 20 || !code.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            throw new DomainValidationException("Room ID: 1–20 letters, digits, '-' or '_'.");
        if (name.Length is < 1 or > 100) throw new DomainValidationException("Room name is required (max 100).");
        var now = clock.UtcNow;
        var (room, ended) = await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            if (await db.Rooms.AnyAsync(r => r.Code == code && r.Id != (id ?? 0), c)) throw new DomainValidationException($"Room ID '{code}' already exists.");
            Room r;
            var ended = new List<int>();
            if (id is null)
            {
                r = new Room { Code = code, Name = name, IsActive = req.IsActive ?? true, CreatedAtUtc = now, UpdatedAtUtc = now };
                db.Rooms.Add(r);
            }
            else
            {
                r = await db.Rooms.FirstOrDefaultAsync(x => x.Id == id, c) ?? throw new DomainValidationException("Room not found.");
                r.Code = code;
                r.Name = name;
                if (req.IsActive is bool active && active != r.IsActive)
                {
                    r.IsActive = active;
                    if (!active)
                    {
                        var inRoom = await db.OperatorSessions.Where(s => s.RoomId == r.Id && s.State == SessionState.Active).ToListAsync(c);
                        foreach (var s in inRoom) OperatorSessionService.End(s, SessionState.Revoked, "Room deactivated", by, now);
                        ended.AddRange(inRoom.Select(s => s.OperatorId));
                    }
                }
                r.UpdatedAtUtc = now;
                // keep the desktop's free-text location in step with the room name
                await db.Operators.Where(o => o.RoomId == r.Id).ExecuteUpdateAsync(u => u.SetProperty(o => o.Location, name), c);
            }
            await db.SaveChangesAsync(c);
            Audit(db, by, id is null ? "RoomCreated" : "RoomUpdated", "Room", r.Id.ToString(), $"{r.Code} {r.Name} active={r.IsActive}", now);
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
            return (r, ended);
        }, ct);
        foreach (var opId in ended) await sessions.PublishPresenceAsync(opId, "revoked");
        return new RoomDto(room.Id, room.Code, room.Name, room.IsActive, 0);
    }

    // ------------------------------------------------------------------ operators

    public async Task<IReadOnlyList<OperatorAdminDto>> OperatorsAsync(CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var stale = network.Current.SessionStaleMinutes;
        await using var db = await factory.CreateDbContextAsync(ct);
        var ops = await db.Operators.AsNoTracking().OrderBy(o => o.EmployeeCode).ToListAsync(ct);
        var rooms = await db.Rooms.AsNoTracking().ToDictionaryAsync(r => r.Id, ct);
        var creds = await db.OperatorCredentials.AsNoTracking().ToDictionaryAsync(c => c.OperatorId, ct);
        var active = await db.OperatorSessions.AsNoTracking().Where(s => s.State == SessionState.Active).ToListAsync(ct);
        var activeByOp = active.ToDictionary(s => s.OperatorId);
        return ops.Select(o =>
        {
            creds.TryGetValue(o.Id, out var c);
            Room? r = o.RoomId is int rid ? rooms.GetValueOrDefault(rid) : null;
            var s = activeByOp.GetValueOrDefault(o.Id);
            return new OperatorAdminDto(o.Id, o.EmployeeCode, o.Name, o.IsActive, o.RoomId, r?.Code, r?.Name,
                c?.PinHash is not null, c?.IssuedAtUtc, c?.ExpiresAtUtc, c?.ExpiresAtUtc <= now, c?.LoginDisabled ?? false, c?.RevokedAtUtc is not null,
                c?.LockedUntilUtc > now ? c.LockedUntilUtc : null, c?.FailedAttempts ?? 0, c?.LastLoginAtUtc,
                s is null ? null : ToDto(s, o, rooms.GetValueOrDefault(s.RoomId), now, stale));
        }).ToList();
    }

    public async Task<OperatorAdminDto> CreateOperatorAsync(SaveOperatorRequest req, string by, CancellationToken ct = default)
    {
        var (number, name) = ValidateOperator(req);
        var now = clock.UtcNow;
        var id = await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            if (await db.Operators.AnyAsync(o => o.EmployeeCode == number, c)) throw new DomainValidationException($"Operator number '{number}' already exists.");
            Room? room = null;
            if (req.RoomId is int rid) room = await db.Rooms.FirstOrDefaultAsync(r => r.Id == rid, c) ?? throw new DomainValidationException("Room not found.");
            var o = new Operator { EmployeeCode = number, Name = name, Location = room?.Name ?? "", RoomId = room?.Id, IsActive = true, CreatedAt = now, UpdatedAt = now };
            db.Operators.Add(o);
            await db.SaveChangesAsync(c);
            Audit(db, by, "OperatorAdded", "Operator", o.Id.ToString(), $"{number} {name} room={room?.Code}", now);
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
            return o.Id;
        }, ct);
        return (await OperatorsAsync(ct)).Single(o => o.Id == id);
    }

    public async Task UpdateOperatorAsync(int id, SaveOperatorRequest req, string by, CancellationToken ct = default)
    {
        var (number, name) = ValidateOperator(req);
        var now = clock.UtcNow;
        await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var o = await db.Operators.FirstOrDefaultAsync(x => x.Id == id, c) ?? throw new DomainValidationException("Operator not found.");
            if (await db.Operators.AnyAsync(x => x.Id != id && x.EmployeeCode == number, c)) throw new DomainValidationException($"Operator number '{number}' already exists.");
            var before = $"{o.EmployeeCode}|{o.Name}";
            var numberChanged = o.EmployeeCode != number;
            o.EmployeeCode = number;
            o.Name = name;
            o.UpdatedAt = now;
            if (numberChanged) await OperatorSessionService.EndAllForOperatorAsync(db, id, SessionState.Revoked, "Operator number changed", by, now, c);
            Audit(db, by, "OperatorUpdated", "Operator", id.ToString(), $"Before: {before}", now);
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
        }, ct);
    }

    /// <summary>Room reassignment ends the active session: the next login must name the new room. History keeps the old room.</summary>
    public async Task<int> AssignRoomAsync(int id, int? roomId, string by, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var ended = await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var o = await db.Operators.FirstOrDefaultAsync(x => x.Id == id, c) ?? throw new DomainValidationException("Operator not found.");
            Room? room = null;
            if (roomId is int rid) room = await db.Rooms.FirstOrDefaultAsync(r => r.Id == rid, c) ?? throw new DomainValidationException("Room not found.");
            if (o.RoomId == roomId) return 0;
            var from = o.RoomId;
            o.RoomId = room?.Id;
            o.Location = room?.Name ?? "";
            o.UpdatedAt = now;
            var n = await OperatorSessionService.EndAllForOperatorAsync(db, id, SessionState.Revoked, "Room reassigned", by, now, c);
            Audit(db, by, "OperatorRoomAssigned", "Operator", id.ToString(), $"{o.EmployeeCode}: room {from?.ToString() ?? "-"} -> {room?.Code ?? "-"}", now);
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
            return n;
        }, ct);
        if (ended > 0) await sessions.PublishPresenceAsync(id, "revoked");
        return ended;
    }

    public Task<int> SetActiveAsync(int id, bool active, string by, CancellationToken ct = default) =>
        ChangeOperatorAsync(id, by, active ? "OperatorActivated" : "OperatorDeactivated", (o, cred) =>
        {
            o.IsActive = active;
            return !active ? "Operator deactivated" : null;
        }, ct);

    public Task<int> SetLoginEnabledAsync(int id, bool enabled, string by, CancellationToken ct = default) =>
        ChangeOperatorAsync(id, by, enabled ? "LoginEnabled" : "LoginDisabled", (o, cred) =>
        {
            if (cred is null) throw new DomainValidationException("Issue a PIN first.");
            cred.LoginDisabled = !enabled;
            return enabled ? null : "Login disabled by administrator";
        }, ct);

    public Task<int> UnlockAsync(int id, string by, CancellationToken ct = default) =>
        ChangeOperatorAsync(id, by, "LockoutCleared", (o, cred) =>
        {
            if (cred is null) return null;
            cred.FailedAttempts = 0;
            cred.LockedUntilUtc = null;
            return null;
        }, ct);

    /// <summary>Revokes access: the PIN is destroyed (a new PIN must be issued) and any session ends.</summary>
    public Task<int> RevokeAccessAsync(int id, string by, CancellationToken ct = default) =>
        ChangeOperatorAsync(id, by, "AccessRevoked", (o, cred) =>
        {
            if (cred is null) return "Access revoked";
            cred.PinHash = null;
            cred.RevokedAtUtc = clock.UtcNow;
            cred.Version++;
            return "Access revoked";
        }, ct);

    public Task<int> ForceLogoutAsync(int id, string by, CancellationToken ct = default) =>
        ChangeOperatorAsync(id, by, "ForceLogout", (_, _) => "Force logout by administrator", ct);

    /// <summary>Generates (or resets) the operator's PIN. Returns the plaintext PIN once; only its hash is stored.</summary>
    public async Task<PinIssuedDto> IssuePinAsync(int id, string by, CancellationToken ct = default)
    {
        var policy = network.Current;
        var pin = PinGenerator.Generate(policy.PinLength);
        var hash = hasher.Hash(pin);
        var now = clock.UtcNow;
        DateTime? expires = policy.PinExpiryDays > 0 ? now.AddDays(policy.PinExpiryDays) : null;
        var (number, ended) = await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var o = await db.Operators.FirstOrDefaultAsync(x => x.Id == id, c) ?? throw new DomainValidationException("Operator not found.");
            var cred = await db.OperatorCredentials.FirstOrDefaultAsync(x => x.OperatorId == id, c);
            var reset = cred is not null;
            if (cred is null)
            {
                cred = new OperatorCredential { OperatorId = id };
                db.OperatorCredentials.Add(cred);
            }
            cred.PinHash = hash;
            cred.IssuedAtUtc = now;
            cred.IssuedBy = by;
            cred.ExpiresAtUtc = expires;
            cred.FailedAttempts = 0;
            cred.LockedUntilUtc = null;
            cred.RevokedAtUtc = null;
            cred.Version++;
            var n = await OperatorSessionService.EndAllForOperatorAsync(db, id, SessionState.Revoked, reset ? "PIN reset" : "PIN issued", by, now, c);
            Audit(db, by, reset ? "PinReset" : "PinIssued", "Operator", id.ToString(), $"{o.EmployeeCode}; expires {(expires?.ToString("u") ?? "never")}; sessions ended {n}", now);
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
            return (o.EmployeeCode, n);
        }, ct);
        logger.LogInformation("PIN issued for operator {Number} by {Admin}", number, by); // never the PIN itself
        if (ended > 0) await sessions.PublishPresenceAsync(id, "revoked");
        return new PinIssuedDto(id, number, pin, expires, ended);
    }

    private async Task<int> ChangeOperatorAsync(int id, string by, string action, Func<Operator, OperatorCredential?, string?> change, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var ended = await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var o = await db.Operators.FirstOrDefaultAsync(x => x.Id == id, c) ?? throw new DomainValidationException("Operator not found.");
            var cred = await db.OperatorCredentials.FirstOrDefaultAsync(x => x.OperatorId == id, c);
            var endReason = change(o, cred);
            o.UpdatedAt = now;
            var n = endReason is null ? 0 : await OperatorSessionService.EndAllForOperatorAsync(db, id, SessionState.Revoked, endReason, by, now, c);
            Audit(db, by, action, "Operator", id.ToString(), $"{o.EmployeeCode}; sessions ended {n}", now);
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
            return n;
        }, ct);
        logger.LogInformation("{Action} for operator {Id} by {Admin} ({Ended} session(s) ended)", action, id, by, ended);
        if (ended > 0) await sessions.PublishPresenceAsync(id, "revoked");
        return ended;
    }

    private static (string Number, string Name) ValidateOperator(SaveOperatorRequest req)
    {
        var number = (req.OperatorNumber ?? "").Trim();
        var name = (req.Name ?? "").Trim();
        if (number.Length is < 1 or > 50 || !number.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            throw new DomainValidationException("Operator number: 1–50 letters, digits, '-' or '_'.");
        if (name.Length is < 1 or > 100) throw new DomainValidationException("Operator name is required (max 100).");
        return (number, name);
    }

    // ------------------------------------------------------------------ sessions, attempts, audit

    public async Task<IReadOnlyList<SessionAdminDto>> SessionsAsync(bool activeOnly, int? operatorId, int take, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var stale = network.Current.SessionStaleMinutes;
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = db.OperatorSessions.AsNoTracking();
        if (activeOnly) q = q.Where(s => s.State == SessionState.Active);
        if (operatorId is int op) q = q.Where(s => s.OperatorId == op);
        var rows = await q.OrderByDescending(s => s.CreatedAtUtc).Take(Math.Clamp(take, 1, 2000)).ToListAsync(ct);
        var ops = await db.Operators.AsNoTracking().ToDictionaryAsync(o => o.Id, ct);
        var rooms = await db.Rooms.AsNoTracking().ToDictionaryAsync(r => r.Id, ct);
        return rows.Select(s => ToDto(s, ops.GetValueOrDefault(s.OperatorId), rooms.GetValueOrDefault(s.RoomId), now, stale)).ToList();
    }

    public async Task<bool> RevokeSessionAsync(Guid sessionId, string by) =>
        await sessions.EndAsync(sessionId, SessionState.Revoked, "Force logout by administrator", by);

    public async Task<IReadOnlyList<LoginAttemptDto>> LoginAttemptsAsync(bool failedOnly, int? operatorId, int take, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = db.LoginAttempts.AsNoTracking();
        if (failedOnly) q = q.Where(a => !a.Succeeded);
        if (operatorId is int op) q = q.Where(a => a.OperatorId == op);
        return (await q.OrderByDescending(a => a.Id).Take(Math.Clamp(take, 1, 2000)).ToListAsync(ct))
            .Select(a => new LoginAttemptDto(a.Id, a.AtUtc, a.Kind, a.RoomCode, a.Identifier, a.OperatorId, a.Succeeded, a.Reason, a.RemoteIp)).ToList();
    }

    public async Task<IReadOnlyList<AuditDto>> AuditAsync(int take, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return (await db.AuditLog.AsNoTracking().OrderByDescending(a => a.Id).Take(Math.Clamp(take, 1, 5000)).ToListAsync(ct))
            .Select(a => new AuditDto(a.Id, a.TimestampUtc, a.User, a.Action, a.EntityType, a.EntityId, a.Details)).ToList();
    }

    public async Task<IReadOnlyList<AdminUserDto>> AdminUsersAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return (await db.AdminUsers.AsNoTracking().OrderBy(u => u.UserName).ToListAsync(ct))
            .Select(u => new AdminUserDto(u.Id, u.UserName, u.DisplayName, u.Role, u.IsActive, u.LastLoginAtUtc)).ToList();
    }

    // ------------------------------------------------------------------ settings

    public ServerSettingsDto GetSettings()
    {
        var n = network.Current;
        return new ServerSettingsDto(settings.Current.MaxQuantity, n.SessionAbsoluteHours, n.SessionStaleMinutes, n.HeartbeatSeconds, n.LockoutThreshold,
            n.LockoutMinutes, n.PinExpiryDays, n.PinLength, n.AllowOfflineBuffering, n.MaxOfflineBuffer, n.AdminSessionHours);
    }

    public async Task<ServerSettingsDto> SaveSettingsAsync(ServerSettingsDto dto, string by, CancellationToken ct = default)
    {
        if (dto.MaxQuantity is < 1 or > 1_000_000_000) throw new DomainValidationException("Maximum quantity must be 1 to 1,000,000,000.");
        var next = new NetworkSettings
        {
            SessionAbsoluteHours = dto.SessionAbsoluteHours, SessionStaleMinutes = dto.SessionStaleMinutes, HeartbeatSeconds = dto.HeartbeatSeconds,
            LockoutThreshold = dto.LockoutThreshold, LockoutMinutes = dto.LockoutMinutes, PinExpiryDays = dto.PinExpiryDays, PinLength = dto.PinLength,
            AllowOfflineBuffering = dto.AllowOfflineBuffering, MaxOfflineBuffer = dto.MaxOfflineBuffer, AdminSessionHours = dto.AdminSessionHours,
        };
        next.Validate();
        await network.SaveAsync(next, ct);
        if (settings.Current.MaxQuantity != dto.MaxQuantity) await settings.SaveAsync(settings.Current with { MaxQuantity = dto.MaxQuantity }, ct);
        var now = clock.UtcNow;
        await writer.EnqueueAsync(async (db, c) =>
        {
            Audit(db, by, "SettingsChanged", "Settings", null, System.Text.Json.JsonSerializer.Serialize(dto), now);
            await db.SaveChangesAsync(c);
        }, ct);
        return GetSettings();
    }

    // ------------------------------------------------------------------ queue processing

    /// <summary>Marks a submission Done. Idempotent. The FCFS sequence and the quantity are never changed.</summary>
    public async Task<(bool Changed, QueueItemDto? Item)> MarkDoneAsync(long id, string by, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var (changed, row) = await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var s = await db.Submissions.FirstOrDefaultAsync(x => x.Id == id, c);
            if (s is null) return (false, (Submission?)null);
            if (s.Status == SubmissionStatus.Done) return (false, s);
            s.Status = SubmissionStatus.Done;
            s.ProcessedAtUtc = now;
            s.ProcessedBy = by;
            db.SubmissionAuditEvents.Add(new SubmissionAuditEvent
            {
                SubmissionId = s.Id, FcfsSequence = s.FcfsSequence, RequestId = s.SubmissionGuid, EventType = SubmissionAuditTypes.Processed, AtUtc = now,
                Actor = "admin:" + by, Details = $"qty {s.Quantity}",
            });
            Audit(db, by, "SubmissionDone", "Submission", s.Id.ToString(), $"#{s.FcfsSequence} {s.OperatorCodeSnapshot} qty {s.Quantity}", now);
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
            return (true, s);
        }, ct);
        if (row is null) return (false, null);
        if (changed) broadcaster.Processed(new SubmissionProcessedDto(row.Id, row.FcfsSequence, row.ProcessedAtUtc!.Value, row.ProcessedBy!));
        return (changed, SubmissionCoordinator.ToItem(row));
    }

    // ------------------------------------------------------------------ helpers

    private static SessionAdminDto ToDto(OperatorSession s, Operator? o, Room? r, DateTime now, int staleMinutes) =>
        new(s.Id, s.OperatorId, o?.EmployeeCode ?? "?", o?.Name ?? "?", r?.Code ?? "?", s.CreatedAtUtc, s.LastSeenAtUtc, s.ExpiresAtUtc, s.EndedAtUtc,
            s.State.ToString(), s.EndReason, s.EndedBy, s.RemoteIp, s.UserAgent,
            s.State == SessionState.Active && s.LastSeenAtUtc < now.AddSeconds(-Math.Min(staleMinutes * 60, 90)));

    private static void Audit(AppDbContext db, string by, string action, string entity, string? id, string? details, DateTime now) =>
        db.AuditLog.Add(new AuditEntry { TimestampUtc = now, User = by, Action = action, EntityType = entity, EntityId = id, Details = details });
}
