using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Domain;

namespace QuantityTracker.Central.Security;

/// <summary>
/// Stand-in sign-in for local development and tests: the X-Dev-User header carries an admin's email. It works ONLY when
/// the environment is Development or Testing; anywhere else the header is ignored and the request is not signed in.
/// Google sign-in (WP03) replaces it; both resolve the person through the same Users table (BR06).
/// </summary>
public sealed class DevHeaderAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IHostEnvironment env,
    CentralDbContext db) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "DevHeader";
    public const string Header = "X-Dev-User";

    public static bool IsAllowed(IHostEnvironment env) => env.IsDevelopment() || env.IsEnvironment("Testing");

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!IsAllowed(env)) return AuthenticateResult.NoResult();
        var email = Request.Headers[Header].ToString().Trim().ToLowerInvariant();
        if (email.Length == 0) return AuthenticateResult.NoResult();

        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == email, Context.RequestAborted);
        if (user is null || user.Status != RecordStatus.Active) return AuthenticateResult.Fail("Not an active admin.");

        var identity = new ClaimsIdentity(Actor.ClaimsFor(user), SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}
