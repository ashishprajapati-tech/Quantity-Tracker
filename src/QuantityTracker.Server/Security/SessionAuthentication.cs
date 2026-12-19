using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using QuantityTracker.Contracts;
using QuantityTracker.Server.Hosting;
using QuantityTracker.Server.Services;

namespace QuantityTracker.Server.Security;

public static class AuthSchemes
{
    public const string Operator = "OperatorSession";
    public const string Admin = "AdminSession";

    // __Host- prefix: the browser only accepts the cookie over HTTPS, for this exact host, Path=/ and no Domain.
    public const string OperatorCookie = "__Host-qt_op";
    public const string AdminCookie = "__Host-qt_admin";
    /// <summary>Long-lived random device marker; lets the same browser resume after its session cookie is lost. Not an identity on its own.</summary>
    public const string DeviceCookie = "__Host-qt_dev";

    public const string CsrfClaim = "qt:csrf";
    public const string SessionIdClaim = "qt:sid";
    public const string OperatorIdClaim = "qt:opid";
    public const string AdminRoleClaim = ClaimTypes.Role;

    public const string AdministratorPolicy = "Administrator";
    public const string SupervisorPolicy = "Supervisor";
}

public sealed class SessionAuthOptions : AuthenticationSchemeOptions;

/// <summary>Base: reads the session cookie, validates it server-side, and answers 401/403 with a JSON <see cref="ApiError"/>.</summary>
public abstract class SessionAuthHandlerBase(IOptionsMonitor<SessionAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<SessionAuthOptions>(options, logger, encoder)
{
    private const string FailureKey = "qt:auth-failure";

    protected abstract string CookieName { get; }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Cookies.TryGetValue(CookieName, out var token) || string.IsNullOrEmpty(token) || token.Length > 200)
            return AuthenticateResult.NoResult();
        var (check, principal) = await ValidateAsync(token);
        if (check == SessionCheck.Valid && principal is not null)
            return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
        Context.Items[FailureKey] = check;
        return AuthenticateResult.Fail(check.ToString());
    }

    protected abstract Task<(SessionCheck, ClaimsPrincipal?)> ValidateAsync(string token);

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var check = Context.Items.TryGetValue(FailureKey, out var v) && v is SessionCheck c ? c : SessionCheck.Invalid;
        var error = check switch
        {
            SessionCheck.Revoked => new ApiError(ErrorCodes.SessionRevoked, "Your session was ended by the administrator or by a sign-in elsewhere. Please log in again."),
            SessionCheck.Expired => new ApiError(ErrorCodes.SessionExpired, "Your session has expired. Please log in again."),
            _ => new ApiError(ErrorCodes.SessionInvalid, "Please log in."),
        };
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.CacheControl = "no-store";
        await Response.WriteAsJsonAsync(error);
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        await Response.WriteAsJsonAsync(new ApiError(ErrorCodes.Forbidden, "You are not allowed to do this."));
    }
}

public sealed class OperatorSessionHandler(IOptionsMonitor<SessionAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder, OperatorSessionService sessions)
    : SessionAuthHandlerBase(options, logger, encoder)
{
    protected override string CookieName => AuthSchemes.OperatorCookie;

    protected override async Task<(SessionCheck, ClaimsPrincipal?)> ValidateAsync(string token)
    {
        var (check, op) = await sessions.ValidateAsync(token, Context.RequestAborted);
        if (op is null) return (check, null);
        Context.Features.Set(op);
        var identity = new ClaimsIdentity(
        [
            new Claim(AuthSchemes.SessionIdClaim, op.SessionId.ToString()),
            new Claim(AuthSchemes.OperatorIdClaim, op.OperatorId.ToString()),
            new Claim(ClaimTypes.Name, op.OperatorNumber),
            new Claim(AuthSchemes.CsrfClaim, op.CsrfToken),
        ], Scheme.Name);
        return (check, new ClaimsPrincipal(identity));
    }
}

public sealed class AdminSessionHandler(IOptionsMonitor<SessionAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder, AdminAuthService admins)
    : SessionAuthHandlerBase(options, logger, encoder)
{
    protected override string CookieName => AuthSchemes.AdminCookie;

    protected override async Task<(SessionCheck, ClaimsPrincipal?)> ValidateAsync(string token)
    {
        var (check, admin) = await admins.ValidateAsync(token, Context.RequestAborted);
        if (admin is null) return (check, null);
        Context.Features.Set(admin);
        var identity = new ClaimsIdentity(
        [
            new Claim(AuthSchemes.SessionIdClaim, admin.SessionId.ToString()),
            new Claim(ClaimTypes.Name, admin.UserName),
            new Claim(AuthSchemes.AdminRoleClaim, admin.Role),
            new Claim(AuthSchemes.CsrfClaim, admin.CsrfToken),
        ], Scheme.Name);
        return (check, new ClaimsPrincipal(identity));
    }
}

/// <summary>
/// Synchronizer-token CSRF protection for cookie-authenticated state changes: the page received the token with its
/// session and must echo it in X-CSRF-Token. Combined with SameSite=Strict cookies and no CORS.
/// </summary>
public sealed class CsrfFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
        {
            var expected = http.User.FindFirst(AuthSchemes.CsrfClaim)?.Value;
            var actual = http.Request.Headers[HeaderNames.Csrf].ToString();
            if (expected is null || !Tokens.FixedTimeEquals(expected, actual))
                return Results.Json(new ApiError(ErrorCodes.CsrfFailed, "Security check failed. Reload the page."), statusCode: StatusCodes.Status403Forbidden);
        }
        return await next(context);
    }
}

/// <summary>Unauthenticated POSTs (login) must carry X-QT-Client, which a cross-site form/navigation cannot send without a CORS preflight (never granted).</summary>
public sealed class ClientHeaderFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (string.IsNullOrEmpty(context.HttpContext.Request.Headers[HeaderNames.Client]))
            return Results.Json(new ApiError(ErrorCodes.CsrfFailed, "Security check failed. Reload the page."), statusCode: StatusCodes.Status403Forbidden);
        return await next(context);
    }
}

/// <summary>Refuses clients outside the configured networks before anything else runs.</summary>
public sealed class NetworkAllowListMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IReadOnlyList<IPNetwork> _allowed;
    private readonly ILogger<NetworkAllowListMiddleware> _logger;

    public NetworkAllowListMiddleware(RequestDelegate next, IOptions<ServerOptions> options, ILogger<NetworkAllowListMiddleware> logger)
    {
        _next = next;
        _logger = logger;
        _allowed = options.Value.AllowedNetworks.Select(IPNetwork.Parse).ToList();
    }

    public Task InvokeAsync(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress;
        // null = in-process test host (no socket). Kestrel always sets the address for real connections.
        if (ip is null || IsAllowed(ip)) return _next(context);
        _logger.LogWarning("Refused request from {Ip} (outside AllowedNetworks)", ip);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return context.Response.WriteAsJsonAsync(new ApiError(ErrorCodes.Forbidden, "This network is not allowed."));
    }

    private bool IsAllowed(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return _allowed.Any(n => n.Contains(ip));
    }
}

public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    private const string Csp = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; " +
                               "frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'";

    public Task InvokeAsync(HttpContext context)
    {
        var h = context.Response.Headers;
        h.ContentSecurityPolicy = Csp;
        h.XContentTypeOptions = "nosniff";
        h.XFrameOptions = "DENY";
        h["Referrer-Policy"] = "no-referrer";
        h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        h["Cross-Origin-Opener-Policy"] = "same-origin";
        if (context.Request.Path.StartsWithSegments("/api")) h.CacheControl = "no-store";
        return next(context);
    }
}
