using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.Infrastructure.Services;
using QuantityTracker.Server.Hosting;
using QuantityTracker.Server.Security;

namespace QuantityTracker.Server.Services;

/// <summary>The identity of a request, derived only from the server-side session (never from request parameters).</summary>
public sealed record AuthenticatedOperator(
    Guid SessionId, int OperatorId, string OperatorNumber, string OperatorName,
    int RoomId, string RoomCode, string RoomName, string CsrfToken, DateTime ExpiresAtUtc);

public enum SessionCheck
{
    Valid,
    Invalid,
    Revoked,
    Expired,
}

public sealed record LoginClient(string? DeviceKey, string? ExistingSessionToken, string? RemoteIp, string? UserAgent);

public sealed record LoginOutcome(int StatusCode, ApiError? Error, string? Token = null, OperatorSessionDto? Session = null)
{
    public bool Success => Error is null;
}

/// <summary>
/// Operator login and the strict single-session rule.
///
/// Policy (documented in docs/NETWORK_ARCHITECTURE.md):
/// <list type="bullet">
/// <item>At most one Active session per operator — enforced by the serialized writer AND a filtered unique index.</item>
/// <item>A second device is refused while the first session is valid, even if that device is temporarily offline.</item>
/// <item>The session ends on logout, admin force-logout/revoke, PIN reset, room reassignment, deactivation, absolute expiry
///   (SessionAbsoluteHours), or when no request/heartbeat has arrived for SessionStaleMinutes.</item>
/// <item>The same browser resumes with its session cookie. If that cookie is gone but the browser still has its device
///   cookie, a correct PIN replaces the old session with a NEW session id (fixation protection).</item>
/// </list>
/// PIN verification (deliberately slow PBKDF2) runs outside the writer so it never delays queue commits; the writer then
/// re-checks the credential version so a PIN reset that happened in between wins.
/// </summary>
public sealed class OperatorSessionService(
    IDbContextFactory<AppDbContext> factory,
    DbWriteQueue writer,
    NetworkSettingsService network,
    ISettingsService settings,
    SecretHasher hasher,
    IClock clock,
    QueueBroadcaster broadcaster,
    LatencyMetrics metrics,
    IOptions<ServerOptions> options,
    ILogger<OperatorSessionService> logger)
{
    private static readonly TimeSpan TouchInterval = TimeSpan.FromSeconds(15);
    private const string GenericInvalid = "Invalid room, operator number or PIN.";

    public ClientPolicyDto Policy()
    {
        var n = network.Current;
        return new ClientPolicyDto(settings.Current.MaxQuantity, n.HeartbeatSeconds, n.AllowOfflineBuffering, n.MaxOfflineBuffer);
    }

    public async Task<LoginOutcome> LoginAsync(OperatorLoginRequest request, LoginClient client, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            return await LoginCoreAsync(request, client, ct);
        }
        finally
        {
            metrics.Record(LatencyMetrics.Login, sw.Elapsed.TotalMilliseconds);
        }
    }

    private async Task<LoginOutcome> LoginCoreAsync(OperatorLoginRequest request, LoginClient client, CancellationToken ct)
    {
        var roomCode = (request.RoomCode ?? "").Trim();
        var number = (request.OperatorNumber ?? "").Trim();
        var pin = request.Pin ?? "";
        var now = clock.UtcNow;
        var policy = network.Current;

        if (roomCode.Length is 0 or > 20 || number.Length is 0 or > 50 || pin.Length is < NetworkSettings.MinPinLength or > NetworkSettings.MaxPinLength || !pin.All(char.IsAsciiDigit))
        {
            hasher.BurnTime(pin);
            await RecordAttemptAsync(roomCode, number, null, false, "Malformed input", client);
            return Fail(401, ErrorCodes.InvalidCredentials, GenericInvalid);
        }

        // ---- read phase (no locks held) -------------------------------------------------------------------------
        Room? room;
        Operator? op;
        OperatorCredential? cred;
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            room = await db.Rooms.AsNoTracking().FirstOrDefaultAsync(r => r.Code == roomCode, ct);
            op = await db.Operators.AsNoTracking().FirstOrDefaultAsync(o => o.EmployeeCode == number, ct);
            cred = op is null ? null : await db.OperatorCredentials.AsNoTracking().FirstOrDefaultAsync(c => c.OperatorId == op.Id, ct);
        }

        if (room is null || op is null || cred is null || op.RoomId != room.Id)
        {
            hasher.BurnTime(pin);
            var reason = room is null ? "Unknown room" : op is null ? "Unknown operator number" : cred is null ? "No PIN issued" : "Operator not assigned to this room";
            await RecordAttemptAsync(roomCode, number, op?.Id, false, reason, client);
            return Fail(401, ErrorCodes.InvalidCredentials, GenericInvalid);
        }

        if (cred.LockedUntilUtc > now)
        {
            await RecordAttemptAsync(roomCode, number, op.Id, false, "Locked out", client);
            return Fail(423, ErrorCodes.LockedOut, "Too many failed attempts. Try again later or contact the administrator.");
        }

        var pinOk = hasher.Verify(pin, cred.PinHash);
        var verifiedVersion = cred.Version;

        // ---- decision phase: serialized writer, one IMMEDIATE transaction -----------------------------------------
        var token = Tokens.New();
        var csrf = Tokens.New();
        var existingTokenHash = client.ExistingSessionToken is { Length: > 0 } t ? Tokens.Hash(t) : null;
        var deviceHash = client.DeviceKey is { Length: > 0 } d ? Tokens.Hash(d) : null;

        var outcome = await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var credential = await db.OperatorCredentials.FirstAsync(x => x.OperatorId == op.Id, c);
            var oper = await db.Operators.AsNoTracking().FirstAsync(x => x.Id == op.Id, c);
            var rm = await db.Rooms.AsNoTracking().FirstAsync(x => x.Id == room.Id, c);

            LoginOutcome Reject(int status, string code, string message, string reason)
            {
                db.LoginAttempts.Add(Attempt(roomCode, number, oper.Id, false, reason, client, now));
                return Fail(status, code, message);
            }

            if (credential.Version != verifiedVersion || !pinOk || credential.PinHash is null)
            {
                if (credential.LockedUntilUtc > now)
                {
                    var r = Reject(423, ErrorCodes.LockedOut, "Too many failed attempts. Try again later or contact the administrator.", "Locked out");
                    await db.SaveChangesAsync(c);
                    await tx.CommitAsync(c);
                    return r;
                }
                credential.FailedAttempts++;
                LoginOutcome result;
                if (credential.FailedAttempts >= policy.LockoutThreshold)
                {
                    credential.LockedUntilUtc = now.AddMinutes(policy.LockoutMinutes);
                    credential.FailedAttempts = 0;
                    result = Reject(423, ErrorCodes.LockedOut, "Too many failed attempts. Try again later or contact the administrator.", $"Wrong PIN; locked for {policy.LockoutMinutes} min");
                }
                else
                {
                    result = Reject(401, ErrorCodes.InvalidCredentials, GenericInvalid, credential.PinHash is null ? "Access revoked" : "Wrong PIN");
                }
                await db.SaveChangesAsync(c);
                await tx.CommitAsync(c);
                return result;
            }

            LoginOutcome? refusal = null;
            if (credential.LockedUntilUtc > now) refusal = Reject(423, ErrorCodes.LockedOut, "Too many failed attempts. Try again later or contact the administrator.", "Locked out");
            else if (!oper.IsActive) refusal = Reject(403, ErrorCodes.LoginDisabled, "This operator account is deactivated. Contact the administrator.", "Operator inactive");
            else if (credential.LoginDisabled) refusal = Reject(403, ErrorCodes.LoginDisabled, "Login is disabled for this operator. Contact the administrator.", "Login disabled");
            else if (!rm.IsActive) refusal = Reject(403, ErrorCodes.LoginDisabled, "This room is not active. Contact the administrator.", "Room inactive");
            else if (credential.ExpiresAtUtc <= now) refusal = Reject(403, ErrorCodes.PinExpired, "Your PIN has expired. Ask the administrator for a new PIN.", "PIN expired");
            if (refusal is not null)
            {
                await db.SaveChangesAsync(c);
                await tx.CommitAsync(c);
                return refusal;
            }

            // Strict single session.
            var active = await db.OperatorSessions.FirstOrDefaultAsync(s => s.OperatorId == oper.Id && s.State == SessionState.Active, c);
            if (active is not null)
            {
                if (active.ExpiresAtUtc <= now || active.LastSeenAtUtc <= now.AddMinutes(-policy.SessionStaleMinutes))
                {
                    End(active, SessionState.Expired, active.ExpiresAtUtc <= now ? "Session lifetime reached" : "No heartbeat (stale)", "system", now);
                }
                else if (deviceHash is not null && active.DeviceKeyHash == deviceHash)
                {
                    End(active, SessionState.Replaced, "Signed in again on the same device", "system", now);
                }
                else
                {
                    var r = Reject(409, ErrorCodes.AlreadyLoggedIn, ErrorCodes.AlreadyLoggedInMessage, "Already logged in on another device");
                    await db.SaveChangesAsync(c);
                    await tx.CommitAsync(c);
                    return r;
                }
            }

            // A different operator's session in this same browser is ended (shared phone, no logout).
            if (existingTokenHash is not null)
            {
                var previous = await db.OperatorSessions.FirstOrDefaultAsync(s => s.TokenHash == existingTokenHash && s.State == SessionState.Active, c);
                if (previous is not null && previous.OperatorId != oper.Id)
                    End(previous, SessionState.LoggedOut, "Another operator signed in on this browser", "system", now);
            }
            await db.SaveChangesAsync(c); // ends first: the filtered unique index must see them inactive before the insert

            var session = new OperatorSession
            {
                Id = Guid.NewGuid(),
                OperatorId = oper.Id,
                RoomId = rm.Id,
                TokenHash = Tokens.Hash(token),
                CsrfToken = csrf,
                DeviceKeyHash = deviceHash,
                UserAgent = Truncate(client.UserAgent, 300),
                RemoteIp = Truncate(client.RemoteIp, 64),
                CreatedAtUtc = now,
                LastSeenAtUtc = now,
                ExpiresAtUtc = now.AddHours(policy.SessionAbsoluteHours),
                State = SessionState.Active,
            };
            db.OperatorSessions.Add(session);
            credential.FailedAttempts = 0;
            credential.LockedUntilUtc = null;
            credential.LastLoginAtUtc = now;
            db.LoginAttempts.Add(Attempt(roomCode, number, oper.Id, true, active?.State == SessionState.Replaced ? "OK (resumed on same device)" : "OK", client, now));
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);

            return new LoginOutcome(200, null, token, new OperatorSessionDto(
                session.Id, oper.Id, oper.EmployeeCode, oper.Name, rm.Id, rm.Code, rm.Name, session.ExpiresAtUtc, csrf, Policy(),
                options.Value.Simulation, now));
        }, CancellationToken.None); // once admitted, the decision is committed even if the client goes away

        if (outcome.Success)
        {
            logger.LogInformation("Operator {Number} logged in to room {Room} (session {Session})", number, roomCode, outcome.Session!.SessionId);
            await PublishPresenceAsync(op.Id, "login");
        }
        else
        {
            logger.LogInformation("Operator login refused for {Number} in room {Room}: {Code}", number, roomCode, outcome.Error!.Code);
        }
        return outcome;
    }

    /// <summary>Validates a session cookie. Expired sessions are ended on the spot; activity is recorded (throttled).</summary>
    public async Task<(SessionCheck Check, AuthenticatedOperator? Operator)> ValidateAsync(string token, CancellationToken ct = default)
    {
        var hash = Tokens.Hash(token);
        var now = clock.UtcNow;
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await (from s in db.OperatorSessions.AsNoTracking()
                         where s.TokenHash == hash
                         join o in db.Operators.AsNoTracking() on s.OperatorId equals o.Id
                         join r in db.Rooms.AsNoTracking() on s.RoomId equals r.Id
                         select new { s.Id, s.State, s.ExpiresAtUtc, s.LastSeenAtUtc, s.CsrfToken, o.EmployeeCode, o.Name, OperatorId = o.Id, RoomId = r.Id, r.Code, RoomName = r.Name })
            .FirstOrDefaultAsync(ct);
        if (row is null) return (SessionCheck.Invalid, null);
        switch (row.State)
        {
            case SessionState.Active: break;
            case SessionState.Revoked:
            case SessionState.Replaced: return (SessionCheck.Revoked, null);
            case SessionState.Expired: return (SessionCheck.Expired, null);
            default: return (SessionCheck.Invalid, null);
        }

        var stale = network.Current.SessionStaleMinutes;
        if (row.ExpiresAtUtc <= now || row.LastSeenAtUtc <= now.AddMinutes(-stale))
        {
            await EndAsync(row.Id, SessionState.Expired, row.ExpiresAtUtc <= now ? "Session lifetime reached" : "No heartbeat (stale)", "system");
            return (SessionCheck.Expired, null);
        }

        if (now - row.LastSeenAtUtc > TouchInterval) _ = TouchAsync(row.Id, now);
        return (SessionCheck.Valid, new AuthenticatedOperator(row.Id, row.OperatorId, row.EmployeeCode, row.Name, row.RoomId, row.Code, row.RoomName, row.CsrfToken, row.ExpiresAtUtc));
    }

    /// <summary>Records activity (heartbeat). Never throws: a failed update only shortens the stale window.</summary>
    public async Task TouchAsync(Guid sessionId, DateTime atUtc)
    {
        try
        {
            await writer.EnqueueAsync(async (db, c) =>
            {
                await db.OperatorSessions.Where(s => s.Id == sessionId && s.State == SessionState.Active && s.LastSeenAtUtc < atUtc)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.LastSeenAtUtc, atUtc), c);
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Session activity update failed");
        }
    }

    public async Task<bool> EndAsync(Guid sessionId, SessionState state, string reason, string by)
    {
        var now = clock.UtcNow;
        var operatorId = await writer.EnqueueAsync(async (db, c) =>
        {
            var s = await db.OperatorSessions.FirstOrDefaultAsync(x => x.Id == sessionId && x.State == SessionState.Active, c);
            if (s is null) return (int?)null;
            End(s, state, reason, by, now);
            await db.SaveChangesAsync(c);
            return s.OperatorId;
        });
        if (operatorId is int id)
        {
            logger.LogInformation("Operator session {Session} ended: {State} ({Reason}) by {By}", sessionId, state, reason, by);
            await PublishPresenceAsync(id, state == SessionState.LoggedOut ? "logout" : state.ToString().ToLowerInvariant());
            return true;
        }
        return false;
    }

    /// <summary>Ends every active session of an operator inside an existing writer transaction. Returns how many.</summary>
    internal static async Task<int> EndAllForOperatorAsync(AppDbContext db, int operatorId, SessionState state, string reason, string by, DateTime now, CancellationToken ct)
    {
        var sessions = await db.OperatorSessions.Where(s => s.OperatorId == operatorId && s.State == SessionState.Active).ToListAsync(ct);
        foreach (var s in sessions) End(s, state, reason, by, now);
        return sessions.Count;
    }

    /// <summary>Expires stale and out-of-lifetime sessions (background sweeper). Returns the affected operator ids.</summary>
    public async Task<IReadOnlyList<int>> SweepAsync(CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var staleBefore = now.AddMinutes(-network.Current.SessionStaleMinutes);
        var ids = await writer.EnqueueAsync(async (db, c) =>
        {
            var expired = await db.OperatorSessions
                .Where(s => s.State == SessionState.Active && (s.ExpiresAtUtc <= now || s.LastSeenAtUtc <= staleBefore))
                .ToListAsync(c);
            foreach (var s in expired) End(s, SessionState.Expired, s.ExpiresAtUtc <= now ? "Session lifetime reached" : "No heartbeat (stale)", "system", now);
            var admins = await db.AdminSessions.Where(s => s.State == SessionState.Active && s.ExpiresAtUtc <= now).ToListAsync(c);
            foreach (var a in admins)
            {
                a.State = SessionState.Expired;
                a.EndedAtUtc = now;
            }
            await db.SaveChangesAsync(c);
            return expired.Select(s => s.OperatorId).ToList();
        }, ct);
        foreach (var id in ids.Distinct()) await PublishPresenceAsync(id, "expired");
        if (ids.Count > 0) logger.LogInformation("Expired {Count} stale/expired operator session(s)", ids.Count);
        return ids;
    }

    public async Task<int> CountActiveAsync(CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var staleBefore = now.AddMinutes(-network.Current.SessionStaleMinutes);
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.OperatorSessions.CountAsync(s => s.State == SessionState.Active && s.ExpiresAtUtc > now && s.LastSeenAtUtc > staleBefore, ct);
    }

    public async Task PublishPresenceAsync(int operatorId, string change)
    {
        try
        {
            broadcaster.Presence(new PresenceChangedDto(await CountActiveAsync(), operatorId, change));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Presence notification failed");
        }
    }

    internal static void End(OperatorSession s, SessionState state, string reason, string by, DateTime now)
    {
        s.State = state;
        s.EndedAtUtc = now;
        s.EndReason = Truncate(reason, 200);
        s.EndedBy = Truncate(by, 100);
    }

    private async Task RecordAttemptAsync(string room, string number, int? operatorId, bool ok, string reason, LoginClient client)
    {
        try
        {
            var now = clock.UtcNow;
            await writer.EnqueueAsync(async (db, c) =>
            {
                db.LoginAttempts.Add(Attempt(room, number, operatorId, ok, reason, client, now));
                await db.SaveChangesAsync(c);
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record login attempt");
        }
    }

    private static LoginAttempt Attempt(string room, string number, int? operatorId, bool ok, string reason, LoginClient client, DateTime now) => new()
    {
        AtUtc = now,
        Kind = "Operator",
        RoomCode = Truncate(room, 40),
        Identifier = Truncate(number, 60),
        OperatorId = operatorId,
        Succeeded = ok,
        Reason = reason,
        RemoteIp = Truncate(client.RemoteIp, 64),
        UserAgent = Truncate(client.UserAgent, 300),
    };

    private static LoginOutcome Fail(int status, string code, string message) => new(status, new ApiError(code, message));

    internal static string? Truncate(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
