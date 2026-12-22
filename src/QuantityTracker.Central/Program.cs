using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Endpoints;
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
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();

// Stage 1: the stand-in sign-in only (it refuses to work outside Development/Testing). Google sign-in arrives in WP03.
builder.Services.AddAuthentication(DevHeaderAuthenticationHandler.SchemeName)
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
app.MapSetupApi();

app.Run();

public partial class Program;
