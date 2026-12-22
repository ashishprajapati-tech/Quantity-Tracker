using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.EntityFrameworkCore;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Endpoints;
using QuantityTracker.Central.Live;
using QuantityTracker.Central.Security;
using QuantityTracker.Central.Services;

var builder = WebApplication.CreateBuilder(args);

var connection = builder.Configuration.GetConnectionString("Central")
    ?? throw new InvalidOperationException("Set ConnectionStrings:Central (environment variable ConnectionStrings__Central).");

builder.Services.AddDbContext<CentralDbContext>(o => o.UseNpgsql(connection));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<AuditService>();
builder.Services.AddScoped<TradeOpener>();
builder.Services.AddScoped<SetupService>();
builder.Services.AddScoped<StationService>();
builder.Services.AddScoped<EntryIngest>();
builder.Services.AddScoped<SubmitService>();
builder.Services.AddScoped<ReportService>();
builder.Services.AddSingleton<WatchRegistry>();
builder.Services.AddSingleton<StationPresence>();
builder.Services.AddSingleton<LiveBroadcaster>();
builder.Services.AddSignalR(o => o.MaximumReceiveMessageSize = 1024 * 1024)
    .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(StationApi.RegisterRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = builder.Configuration.GetValue("Stations:RegistrationsPerMinutePerIp", 10), Window = TimeSpan.FromMinutes(1),
        }));
    o.AddPolicy("sign-in", http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = builder.Configuration.GetValue($"{AuthOptions.Section}:SignInsPerMinutePerIp", 60), Window = TimeSpan.FromMinutes(1),
        }));
});
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();

// Sign-in (WP03). Admins sign in with Google in the desktop app and get a short session token from this server.
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.Section));
builder.Services.AddSingleton<IConfigurationManager<OpenIdConnectConfiguration>>(sp =>
{
    var authority = builder.Configuration[$"{AuthOptions.Section}:Authority"] ?? new AuthOptions().Authority;
    return new ConfigurationManager<OpenIdConnectConfiguration>($"{authority.TrimEnd('/')}/.well-known/openid-configuration",
        new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever { RequireHttps = true });
});
builder.Services.AddSingleton<IGoogleTokenValidator, GoogleTokenValidator>();
builder.Services.AddSingleton<SessionTokens>();
builder.Services.AddScoped<SignInService>();

// Three ways in, picked by the request: a station PC's key, an admin's session token (header, or access_token on the
// live hub), or the stand-in sign-in header, which works only in Development/Testing.
builder.Services.AddAuthentication("Auto")
    .AddPolicyScheme("Auto", "Station, session or stand-in", o => o.ForwardDefaultSelector = http =>
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (header.StartsWith(StationAuthenticationHandler.Prefix, StringComparison.Ordinal)) return StationAuthenticationHandler.SchemeName;
        if (header.StartsWith("Bearer ", StringComparison.Ordinal) ||
            (http.Request.Path.StartsWithSegments("/hubs") && http.Request.Query.ContainsKey("access_token")))
            return SessionTokens.Scheme;
        return DevHeaderAuthenticationHandler.SchemeName;
    })
    .AddScheme<AuthenticationSchemeOptions, StationAuthenticationHandler>(StationAuthenticationHandler.SchemeName, null)
    .AddScheme<AuthenticationSchemeOptions, DevHeaderAuthenticationHandler>(DevHeaderAuthenticationHandler.SchemeName, null)
    .AddJwtBearer(SessionTokens.Scheme, _ => { });
builder.Services.AddOptions<JwtBearerOptions>(SessionTokens.Scheme).Configure<SessionTokens>((o, tokens) =>
{
    o.MapInboundClaims = false;
    o.TokenValidationParameters = tokens.Parameters();
    o.Events = new JwtBearerEvents
    {
        // Browsers and SignalR cannot set headers on a WebSocket: the hub takes the token from the query string.
        OnMessageReceived = ctx =>
        {
            if (ctx.HttpContext.Request.Path.StartsWithSegments("/hubs") && ctx.Request.Query.TryGetValue("access_token", out var t))
                ctx.Token = t;
            return Task.CompletedTask;
        },
        // Every request re-reads the admin: one removed or changed in the app is cut off or changed at once.
        OnTokenValidated = async ctx =>
        {
            var db = ctx.HttpContext.RequestServices.GetRequiredService<CentralDbContext>();
            var uid = int.TryParse(ctx.Principal?.FindFirstValue(Actor.UserIdClaim), out var id) ? id : 0;
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == uid);
            if (user is null || user.Status != RecordStatus.Active)
            {
                ctx.Fail("Your access has been removed.");
                return;
            }
            ctx.Principal = new ClaimsPrincipal(new ClaimsIdentity(Actor.ClaimsFor(user), SessionTokens.Scheme));
        },
    };
});
builder.Services.AddAuthorization();

var app = builder.Build();

if (app.Configuration.GetValue("Database:MigrateOnStartup", false))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<CentralDbContext>().Database.MigrateAsync();
}
{
    using var scope = app.Services.CreateScope();
    var setup = scope.ServiceProvider.GetRequiredService<SetupService>();
    if (await setup.BootstrapAsync(app.Configuration["Bootstrap:GlobalAdminEmail"]))
        app.Logger.LogInformation("Created the first global admin from Bootstrap:GlobalAdminEmail.");
}

app.UseMiddleware<ErrorMapping>();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapSetupApi();
app.MapStationApi();
app.MapReportApi();
app.MapPost("/auth/google", (HttpContext h, SignInService s, QuantityTracker.Contracts.GoogleSignInRequest r, CancellationToken ct) =>
        s.SignInAsync(r, h.Request.Headers[Actor.PcHeader].ToString() is { Length: > 0 } pc ? pc : null, ct))
    .AllowAnonymous().RequireRateLimiting("sign-in");
app.MapHub<LiveHub>(QuantityTracker.Contracts.LiveHubNames.Path);

app.Run();

public partial class Program;
