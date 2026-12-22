using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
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
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();

// Station PCs sign with their key; admins (for now) with the stand-in sign-in, which refuses to work outside
// Development/Testing. Google sign-in arrives in WP03. The "Auto" scheme picks one by the Authorization header.
builder.Services.AddAuthentication("Auto")
    .AddPolicyScheme("Auto", "Station or admin", o => o.ForwardDefaultSelector = http =>
        http.Request.Headers.Authorization.ToString().StartsWith(StationAuthenticationHandler.Prefix, StringComparison.Ordinal)
            ? StationAuthenticationHandler.SchemeName
            : DevHeaderAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, StationAuthenticationHandler>(StationAuthenticationHandler.SchemeName, null)
    .AddScheme<AuthenticationSchemeOptions, DevHeaderAuthenticationHandler>(DevHeaderAuthenticationHandler.SchemeName, null);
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
app.MapHub<LiveHub>(QuantityTracker.Contracts.LiveHubNames.Path);

app.Run();

public partial class Program;
