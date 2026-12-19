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

public sealed record AuthenticatedAdmin(Guid SessionId, int UserId, string UserName, string DisplayName, string Role, string CsrfToken, DateTime ExpiresAtUtc);

public sealed record AdminLoginOutcome(int StatusCode, ApiError? Error, string? Token = null, AdminSessionDto? Session = null)
{
    public bool Success => Error is null;
}

/// <summary>Administrator accounts and sessions (web console and the desktop dashboard client).</summary>
public sealed class AdminAuthService(
    IDbContextFactory<AppDbContext> factory,
    DbWriteQueue writer,
    NetworkSettingsService network,
    SecretHasher hasher,
    IClock clock,
    IOptions<ServerOptions> options,
    ILogger<AdminAuthService> logger)
{
    public const int MinPasswordLength = 10;
    private const string GenericInvalid = "Invalid user name or password.";

    public async Task<AdminLoginOutcome> LoginAsync(AdminLoginRequest request, string? remoteIp, string? userAgent, CancellationToken ct = default)
    {
        var userName = (request.UserName ?? "").Trim();
        var password = request.Password ?? "";
        var kind = string.Equals(request.ClientKind, "Desktop", StringComparison.OrdinalIgnoreCase) ? "Desktop" : "Web";
        var now = clock.UtcNow;
        var policy = network.Current;

        AdminUser? user = null;
        if (userName.Length is > 0 and <= 50 && password.Length is > 0 and <= 200)
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            user = await db.AdminUsers.AsNoTracking().FirstOrDefaultAsync(u => u.UserName == userName, ct);
        }
        if (user is null)
        {
            hasher.BurnTime(password);
            await RecordAsync(userName, null, false, "Unknown user", remoteIp, userAgent);
            return new AdminLoginOutcome(401, new ApiError(ErrorCodes.InvalidCredentials, GenericInvalid));
        }
        if (user.LockedUntilUtc > now)
        {
            await RecordAsync(userName, user.Id, false, "Locked out", remoteIp, userAgent);
            return new AdminLoginOutcome(423, new ApiError(ErrorCodes.LockedOut, "Too many failed attempts. Try again later."));
        }

        var ok = hasher.Verify(password, user.PasswordHash);
        var token = Tokens.New();
        var csrf = Tokens.New();
        var outcome = await writer.EnqueueAsync(async (db, c) =>
        {
            var u = await db.AdminUsers.FirstAsync(x => x.Id == user.Id, c);
            AdminLoginOutcome result;
            if (!ok || u.PasswordHash != user.PasswordHash)
            {
                u.FailedAttempts++;
                if (u.FailedAttempts >= policy.LockoutThreshold)
                {
                    u.LockedUntilUtc = now.AddMinutes(policy.LockoutMinutes);
                    u.FailedAttempts = 0;
                }
                db.LoginAttempts.Add(Attempt(userName, u.Id, false, "Wrong password", remoteIp, userAgent, now));
                result = new AdminLoginOutcome(401, new ApiError(ErrorCodes.InvalidCredentials, GenericInvalid));
            }
            else if (!u.IsActive)
            {
                db.LoginAttempts.Add(Attempt(userName, u.Id, false, "Account disabled", remoteIp, userAgent, now));
                result = new AdminLoginOutcome(403, new ApiError(ErrorCodes.LoginDisabled, "This administrator account is disabled."));
            }
            else
            {
                var session = new AdminSession
                {
                    Id = Guid.NewGuid(), AdminUserId = u.Id, TokenHash = Tokens.Hash(token), CsrfToken = csrf, ClientKind = kind,
                    RemoteIp = OperatorSessionService.Truncate(remoteIp, 64), CreatedAtUtc = now, LastSeenAtUtc = now,
                    ExpiresAtUtc = now.AddHours(policy.AdminSessionHours), State = SessionState.Active,
                };
                db.AdminSessions.Add(session);
                u.FailedAttempts = 0;
                u.LockedUntilUtc = null;
                u.LastLoginAtUtc = now;
                db.LoginAttempts.Add(Attempt(userName, u.Id, true, "OK (" + kind + ")", remoteIp, userAgent, now));
                result = new AdminLoginOutcome(200, null, token,
                    new AdminSessionDto(session.Id, u.UserName, u.DisplayName, u.Role, session.ExpiresAtUtc, csrf, options.Value.Simulation));
            }
            await db.SaveChangesAsync(c);
            return result;
        }, CancellationToken.None);

        if (outcome.Success) logger.LogInformation("Administrator {User} signed in ({Kind})", userName, kind);
        else logger.LogWarning("Administrator sign-in refused for {User}: {Code}", userName, outcome.Error!.Code);
        return outcome;
    }

    public async Task<(SessionCheck, AuthenticatedAdmin?)> ValidateAsync(string token, CancellationToken ct = default)
    {
        var hash = Tokens.Hash(token);
        var now = clock.UtcNow;
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await (from s in db.AdminSessions.AsNoTracking()
                         where s.TokenHash == hash
                         join u in db.AdminUsers.AsNoTracking() on s.AdminUserId equals u.Id
                         select new { s.Id, s.State, s.ExpiresAtUtc, s.LastSeenAtUtc, s.CsrfToken, UserId = u.Id, u.UserName, u.DisplayName, u.Role, u.IsActive })
            .FirstOrDefaultAsync(ct);
        if (row is null) return (SessionCheck.Invalid, null);
        if (row.State != SessionState.Active) return (row.State == SessionState.Expired ? SessionCheck.Expired : SessionCheck.Revoked, null);
        if (!row.IsActive) return (SessionCheck.Revoked, null);
        if (row.ExpiresAtUtc <= now) return (SessionCheck.Expired, null);
        if (now - row.LastSeenAtUtc > TimeSpan.FromMinutes(1))
        {
            _ = writer.EnqueueAsync(async (d, c) =>
            {
                await d.AdminSessions.Where(s => s.Id == row.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastSeenAtUtc, now), c);
            }).ContinueWith(t => logger.LogWarning(t.Exception, "Admin session touch failed"), TaskContinuationOptions.OnlyOnFaulted);
        }
        return (SessionCheck.Valid, new AuthenticatedAdmin(row.Id, row.UserId, row.UserName, row.DisplayName, row.Role, row.CsrfToken, row.ExpiresAtUtc));
    }

    public Task LogoutAsync(Guid sessionId)
    {
        var now = clock.UtcNow;
        return writer.EnqueueAsync(async (db, c) =>
        {
            await db.AdminSessions.Where(s => s.Id == sessionId && s.State == SessionState.Active)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.State, SessionState.LoggedOut).SetProperty(s => s.EndedAtUtc, now), c);
        });
    }

    public static void ValidatePassword(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
            throw new DomainValidationException($"The password must be at least {MinPasswordLength} characters.");
        if (password.Length > 200) throw new DomainValidationException("The password is too long.");
    }

    /// <summary>Creates an administrator (command line bootstrap and the admin console).</summary>
    public async Task<AdminUser> CreateAsync(string userName, string displayName, string role, string password, string by, CancellationToken ct = default)
    {
        userName = (userName ?? "").Trim();
        if (userName.Length is < 3 or > 50 || !userName.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-'))
            throw new DomainValidationException("User name: 3–50 letters, digits, '.', '_' or '-'.");
        if (role is not (AdminRoles.Administrator or AdminRoles.Supervisor)) throw new DomainValidationException("Role must be Administrator or Supervisor.");
        ValidatePassword(password);
        var hash = hasher.Hash(password);
        var now = clock.UtcNow;
        return await writer.EnqueueAsync(async (db, c) =>
        {
            if (await db.AdminUsers.AnyAsync(u => u.UserName == userName, c)) throw new DomainValidationException($"User '{userName}' already exists.");
            var u = new AdminUser
            {
                UserName = userName, DisplayName = string.IsNullOrWhiteSpace(displayName) ? userName : displayName.Trim(), PasswordHash = hash,
                Role = role, IsActive = true, CreatedAtUtc = now,
            };
            db.AdminUsers.Add(u);
            db.AuditLog.Add(new AuditEntry { TimestampUtc = now, User = by, Action = "AdminUserCreated", EntityType = "AdminUser", EntityId = userName, Details = role });
            await db.SaveChangesAsync(c);
            return u;
        }, ct);
    }

    public async Task UpdateAsync(int id, string? displayName, string? role, string? password, bool? isActive, string by, CancellationToken ct = default)
    {
        if (role is not null and not (AdminRoles.Administrator or AdminRoles.Supervisor)) throw new DomainValidationException("Role must be Administrator or Supervisor.");
        string? hash = null;
        if (!string.IsNullOrEmpty(password))
        {
            ValidatePassword(password);
            hash = hasher.Hash(password);
        }
        var now = clock.UtcNow;
        await writer.EnqueueAsync(async (db, c) =>
        {
            var u = await db.AdminUsers.FirstOrDefaultAsync(x => x.Id == id, c) ?? throw new DomainValidationException("User not found.");
            var demotingOrDisabling = (role is not null && role != AdminRoles.Administrator) || isActive == false;
            if (demotingOrDisabling && u.Role == AdminRoles.Administrator &&
                await db.AdminUsers.CountAsync(x => x.IsActive && x.Role == AdminRoles.Administrator && x.Id != id, c) == 0)
                throw new DomainValidationException("At least one active Administrator must remain.");
            if (displayName is not null) u.DisplayName = displayName.Trim();
            if (role is not null) u.Role = role;
            if (isActive is bool a) u.IsActive = a;
            if (hash is not null)
            {
                u.PasswordHash = hash;
                u.FailedAttempts = 0;
                u.LockedUntilUtc = null;
            }
            if (hash is not null || isActive == false || role is not null)
                await db.AdminSessions.Where(s => s.AdminUserId == id && s.State == SessionState.Active)
                    .ExecuteUpdateAsync(x => x.SetProperty(s => s.State, SessionState.Revoked).SetProperty(s => s.EndedAtUtc, now), c);
            db.AuditLog.Add(new AuditEntry { TimestampUtc = now, User = by, Action = "AdminUserUpdated", EntityType = "AdminUser", EntityId = u.UserName,
                Details = $"role={u.Role} active={u.IsActive}{(hash is null ? "" : " password changed")}" });
            await db.SaveChangesAsync(c);
        }, ct);
    }

    public async Task<int> CountAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.AdminUsers.CountAsync(ct);
    }

    private async Task RecordAsync(string userName, int? id, bool ok, string reason, string? ip, string? ua)
    {
        try
        {
            var now = clock.UtcNow;
            await writer.EnqueueAsync(async (db, c) =>
            {
                db.LoginAttempts.Add(Attempt(userName, id, ok, reason, ip, ua, now));
                await db.SaveChangesAsync(c);
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record admin login attempt");
        }
    }

    private static LoginAttempt Attempt(string userName, int? id, bool ok, string reason, string? ip, string? ua, DateTime now) => new()
    {
        AtUtc = now, Kind = "Admin", Identifier = OperatorSessionService.Truncate(userName, 60), AdminUserId = id, Succeeded = ok, Reason = reason,
        RemoteIp = OperatorSessionService.Truncate(ip, 64), UserAgent = OperatorSessionService.Truncate(ua, 300),
    };
}
