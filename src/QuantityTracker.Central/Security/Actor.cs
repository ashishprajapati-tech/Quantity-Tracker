using System.Security.Claims;
using QuantityTracker.Central.Domain;

namespace QuantityTracker.Central.Security;

/// <summary>The signed-in admin making a request, as the authentication handler resolved it from the Users table.</summary>
public sealed record Actor(int UserId, string Email, Role Role, int? RegionId, int? RoomId, string? Pc)
{
    public const string UserIdClaim = "qtc:uid";
    public const string RoleClaim = "qtc:role";
    public const string RegionClaim = "qtc:region";
    public const string RoomClaim = "qtc:room";
    public const string PcHeader = "X-QTC-PC";

    public bool IsGlobal => Role == Role.Global;

    public static IEnumerable<Claim> ClaimsFor(AppUser u)
    {
        yield return new Claim(UserIdClaim, u.Id.ToString());
        yield return new Claim(ClaimTypes.Email, u.Email);
        yield return new Claim(ClaimTypes.Name, u.Name);
        yield return new Claim(RoleClaim, u.Role.ToString());
        if (u.RegionId is { } r) yield return new Claim(RegionClaim, r.ToString());
        if (u.RoomId is { } m) yield return new Claim(RoomClaim, m.ToString());
    }

    public static Actor From(HttpContext http)
    {
        var p = http.User;
        if (p.Identity?.IsAuthenticated != true) throw new UnauthorizedException();
        if (p.HasClaim(c => c.Type == StationAuthenticationHandler.StationClaim))
            throw new ForbiddenException("A station PC cannot use admin functions.");
        static int? Int(string? v) => int.TryParse(v, out var i) ? i : null;
        var pc = http.Request.Headers[PcHeader].ToString();
        return new Actor(
            Int(p.FindFirstValue(UserIdClaim)) ?? throw new UnauthorizedException(),
            p.FindFirstValue(ClaimTypes.Email) ?? throw new UnauthorizedException(),
            Enum.Parse<Role>(p.FindFirstValue(RoleClaim) ?? throw new UnauthorizedException()),
            Int(p.FindFirstValue(RegionClaim)),
            Int(p.FindFirstValue(RoomClaim)),
            string.IsNullOrWhiteSpace(pc) ? null : pc.Trim()[..Math.Min(pc.Trim().Length, 80)]);
    }
}

public sealed class UnauthorizedException() : Exception("Sign in first.");
public sealed class ForbiddenException(string message) : Exception(message);
public sealed class NotFoundException(string message) : Exception(message);
public sealed class ConflictException(string message) : Exception(message);
