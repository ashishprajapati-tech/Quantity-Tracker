using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Services;
using QuantityTracker.Contracts;

namespace QuantityTracker.Central.Security;

/// <summary>Sign-in settings (section "Auth"). No secret has a default: the signing key comes from Secret Manager in production.</summary>
public sealed class AuthOptions
{
    public const string Section = "Auth";

    /// <summary>OpenID Connect issuer. Google today; another provider (Microsoft Entra ID) is a settings change (DEC on OIDC).</summary>
    public string Authority { get; set; } = "https://accounts.google.com";
    /// <summary>OAuth client IDs whose ID tokens are accepted (the desktop app's client).</summary>
    public string[] ClientIds { get; set; } = [];
    /// <summary>Only accounts of this Workspace domain may sign in (US01 AC01).</summary>
    public string HostedDomain { get; set; } = "newjaisa.com";
    /// <summary>Base64, at least 32 bytes. Signs this server's session tokens.</summary>
    public string? SigningKey { get; set; }
    public string Issuer { get; set; } = "qtc-central";
    /// <summary>Session token lifetime. The app renews through Google, so a suspended account is cut off within this time (US01 AC03).</summary>
    public int SessionMinutes { get; set; } = 15;
    /// <summary>A sign-in lasts at most this long; then the admin signs in again.</summary>
    public int MaxSessionHours { get; set; } = 12;
}

/// <summary>Who Google says signed in.</summary>
public sealed record GoogleIdentity(string Email, string Name, string? HostedDomain, bool EmailVerified);

public interface IGoogleTokenValidator
{
    Task<GoogleIdentity> ValidateAsync(string idToken, CancellationToken ct);
}

/// <summary>Checks a Google ID token: Google's signature (keys from its discovery document), issuer, audience and lifetime.</summary>
public sealed class GoogleTokenValidator(
    IConfigurationManager<OpenIdConnectConfiguration> discovery, IOptions<AuthOptions> options, TimeProvider clock) : IGoogleTokenValidator
{
    public async Task<GoogleIdentity> ValidateAsync(string idToken, CancellationToken ct)
    {
        var o = options.Value;
        if (o.ClientIds.Length == 0) throw new InvalidOperationException("Auth:ClientIds is not set: Google sign-in is not configured on this server.");
        var config = await discovery.GetConfigurationAsync(ct);
        var authority = o.Authority.TrimEnd('/');
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidIssuers = [authority, new Uri(authority).Host], // Google uses both forms
            ValidAudiences = o.ClientIds,
            IssuerSigningKeys = config.SigningKeys,
            LifetimeValidator = (nbf, exp, _, _) => Lifetime(clock, nbf, exp),
            ClockSkew = TimeSpan.FromMinutes(2),
        });
        if (!result.IsValid) throw new UnauthorizedSignInException("Google sign-in could not be verified. Please sign in again.");

        var c = result.Claims;
        var email = (c.TryGetValue("email", out var e) ? e as string : null)?.Trim().ToLowerInvariant()
                    ?? throw new UnauthorizedSignInException("Google did not share the account's email address.");
        var verified = c.TryGetValue("email_verified", out var v) && v is true or "true";
        return new GoogleIdentity(email, c.TryGetValue("name", out var n) ? n as string ?? email : email,
            c.TryGetValue("hd", out var hd) ? hd as string : null, verified);
    }

    internal static bool Lifetime(TimeProvider clock, DateTime? notBefore, DateTime? expires)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var skew = TimeSpan.FromMinutes(2);
        return (notBefore is null || notBefore.Value.ToUniversalTime() <= now + skew) && expires is not null && expires.Value.ToUniversalTime() > now - skew;
    }
}

public sealed class UnauthorizedSignInException(string message) : Exception(message);

/// <summary>Issues and reads this server's own session tokens (HS256, short-lived).</summary>
public sealed class SessionTokens
{
    public const string Scheme = "Session";
    public const string SessionStartClaim = "qtc:sst";
    private readonly AuthOptions _options;
    private readonly TimeProvider _clock;

    public SessionTokens(IOptions<AuthOptions> options, TimeProvider clock, IHostEnvironment env, ILogger<SessionTokens> logger)
    {
        _options = options.Value;
        _clock = clock;
        var key = _options.SigningKey is { Length: > 0 } k ? Convert.FromBase64String(k) : null;
        if (key is null)
        {
            if (!(env.IsDevelopment() || env.IsEnvironment("Testing")))
                throw new InvalidOperationException("Auth:SigningKey is not set. Put a random 32-byte base64 key in Secret Manager (environment variable Auth__SigningKey).");
            key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            logger.LogWarning("Auth:SigningKey not set: using a temporary key. Sessions end when the server restarts (Development only).");
        }
        if (key.Length < 32) throw new InvalidOperationException("Auth:SigningKey must be at least 32 bytes.");
        Key = new SymmetricSecurityKey(key);
    }

    public SymmetricSecurityKey Key { get; }

    public (string Token, DateTime ExpiresAtUtc) Issue(AppUser user, DateTime sessionStartedUtc)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var expires = now.AddMinutes(_options.SessionMinutes);
        var claims = Actor.ClaimsFor(user).ToDictionary(c => c.Type, c => (object)c.Value);
        claims[SessionStartClaim] = new DateTimeOffset(sessionStartedUtc).ToUnixTimeMilliseconds();
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = _options.Issuer,
            Audience = _options.Issuer,
            Claims = claims,
            IssuedAt = now,
            NotBefore = now,
            Expires = expires,
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
        });
        return (token, expires);
    }

    public TokenValidationParameters Parameters(bool checkLifetime = true) => new()
    {
        ValidIssuer = _options.Issuer,
        ValidAudience = _options.Issuer,
        IssuerSigningKey = Key,
        ValidateLifetime = checkLifetime,
        LifetimeValidator = checkLifetime ? (nbf, exp, _, _) => GoogleTokenValidator.Lifetime(_clock, nbf, exp) : null,
        ClockSkew = TimeSpan.Zero,
        NameClaimType = ClaimTypes.Name,
    };

    /// <summary>When the session behind a (possibly expired) token of ours started; null if the token is not ours.</summary>
    public async Task<(int UserId, DateTime Started)?> ReadSessionAsync(string token)
    {
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, Parameters(checkLifetime: false));
        if (!result.IsValid || !result.Claims.TryGetValue(SessionStartClaim, out var sst) || !result.Claims.TryGetValue(Actor.UserIdClaim, out var uid))
            return null;
        return (int.Parse(uid.ToString()!), DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(sst)).UtcDateTime);
    }
}

/// <summary>Google ID token in, session token out (WP03, US01).</summary>
public sealed class SignInService(
    CentralDbContext db, IGoogleTokenValidator google, SessionTokens tokens, AuditService audit, IOptions<AuthOptions> options, TimeProvider clock)
{
    public async Task<SignInResponse> SignInAsync(GoogleSignInRequest request, string? pc, CancellationToken ct = default)
    {
        var o = options.Value;
        var who = await google.ValidateAsync(request.IdToken ?? "", ct);
        if (!who.EmailVerified) throw new UnauthorizedSignInException("Google has not verified this account's email address.");
        if (!string.Equals(who.HostedDomain, o.HostedDomain, StringComparison.OrdinalIgnoreCase) ||
            !who.Email.EndsWith("@" + o.HostedDomain, StringComparison.OrdinalIgnoreCase))
            throw new ForbiddenException($"Only @{o.HostedDomain} Google accounts can sign in. You used {who.Email}.");

        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == who.Email, ct);
        if (user is null || user.Status != RecordStatus.Active)
            throw new ForbiddenException($"{who.Email} is not an admin of Quantity Control Center. Ask the global admin to add you.");

        var now = clock.GetUtcNow().UtcDateTime;
        var started = now;
        var renewal = false;
        if (!string.IsNullOrEmpty(request.PreviousSession) && await tokens.ReadSessionAsync(request.PreviousSession) is { } previous && previous.UserId == user.Id)
        {
            started = previous.Started;
            renewal = true;
        }
        if (now - started > TimeSpan.FromHours(o.MaxSessionHours))
            throw new UnauthorizedSignInException($"Your session has ended after {o.MaxSessionHours} hours. Please sign in again.");

        if (!renewal)
        {
            audit.Add(user.Email, pc, "user.signed-in", $"user:{user.Id}", null, new { method = "google" }, user.RegionId);
            await db.SaveChangesAsync(ct);
        }
        var (token, expires) = tokens.Issue(user, started);
        return new SignInResponse(token, expires, started, user.Id, user.Email, user.Name, user.Role.ToString(), user.RegionId, user.RoomId);
    }
}
