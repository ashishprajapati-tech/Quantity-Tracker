using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Domain;

namespace QuantityTracker.Central.Security;

/// <summary>
/// A registered station PC signs every request with its own key: <c>Authorization: Station {stationId}.{secret}</c>
/// (US03 AC02). No person needs to be signed in on the PC. The server keeps only the SHA-256 of the key and checks the
/// station is still active on every request, so a revoked PC is refused at once (US03 AC03).
/// </summary>
public sealed class StationAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    CentralDbContext db) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Station";
    public const string Prefix = "Station ";
    public const string StationClaim = "qtc:station";
    public const string StationRoomClaim = "qtc:station-room";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith(Prefix, StringComparison.Ordinal)) return AuthenticateResult.NoResult();
        if (!StationKeys.TryParse(header[Prefix.Length..].Trim(), out var stationId, out _))
            return AuthenticateResult.Fail("Malformed station key.");

        var station = await db.Stations.AsNoTracking().FirstOrDefaultAsync(s => s.Id == stationId, Context.RequestAborted);
        if (station?.KeyHash is null || !StationKeys.Matches(header[Prefix.Length..].Trim(), station.KeyHash))
            return AuthenticateResult.Fail("Unknown station key.");
        if (station.Status != StationStatus.Active) return AuthenticateResult.Fail("This PC has been revoked.");

        var identity = new ClaimsIdentity(
        [
            new Claim(StationClaim, station.Id.ToString()),
            new Claim(StationRoomClaim, station.RoomId.ToString()),
            new Claim(ClaimTypes.Name, $"station:{station.Id}"),
        ], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}

/// <summary>Station keys and one-time registration codes: made here, stored only as hashes.</summary>
public static class StationKeys
{
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O, 1/I: read aloud over the phone

    /// <summary>A new key, <c>{stationId}.{43 random base64url characters}</c> (256 bits).</summary>
    public static string NewKey(int stationId) =>
        $"{stationId}.{Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";

    public static bool TryParse(string key, out int stationId, out string secret)
    {
        stationId = 0;
        secret = "";
        var dot = key.IndexOf('.');
        if (dot <= 0 || !int.TryParse(key.AsSpan(0, dot), out stationId)) return false;
        secret = key[(dot + 1)..];
        return secret.Length >= 32;
    }

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static bool Matches(string key, string storedHash) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(key)), Encoding.ASCII.GetBytes(storedHash));

    /// <summary>A code like <c>K7QM-4PXT</c>: 8 characters from 32 (40 bits), valid 30 minutes, once.</summary>
    public static string NewCode()
    {
        Span<char> c = stackalloc char[8];
        for (var i = 0; i < c.Length; i++) c[i] = CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];
        return $"{c[..4]}-{c[4..]}";
    }

    /// <summary>Upper case without dashes or spaces, so "k7qm 4pxt" and "K7QM-4PXT" are the same code.</summary>
    public static string NormalizeCode(string? code) =>
        new((code ?? "").ToUpperInvariant().Where(ch => ch is not ('-' or ' ')).ToArray());
}

/// <summary>The station PC making a request.</summary>
public sealed record StationCaller(int StationId, int RoomId)
{
    public static StationCaller? TryFrom(ClaimsPrincipal p) =>
        int.TryParse(p.FindFirstValue(StationAuthenticationHandler.StationClaim), out var id) &&
        int.TryParse(p.FindFirstValue(StationAuthenticationHandler.StationRoomClaim), out var room)
            ? new StationCaller(id, room)
            : null;

    public static StationCaller From(ClaimsPrincipal p) =>
        TryFrom(p) ?? (p.Identity?.IsAuthenticated == true
            ? throw new ForbiddenException("Only a registered station PC can do this.")
            : throw new UnauthorizedException());
}
