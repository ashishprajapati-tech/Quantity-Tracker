using Microsoft.Extensions.Hosting.WindowsServices;
using QuantityTracker.Server.Hosting;
using Serilog;

// Quantity Tracker central server: operator web app + admin console + API + SignalR, one authoritative FCFS coordinator.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = ServerComposition.NormalizeArgs(args),
    ContentRootPath = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : null,
});
builder.Host.UseWindowsService(o => o.ServiceName = ServerComposition.ServiceName);
builder.Host.UseSerilog((_, services, lc) => ServerComposition.ConfigureSerilog(services, lc), preserveStaticLogger: true);
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = 1024 * 1024;
});
builder.Services.AddQuantityTrackerServer(builder.Configuration);

var app = builder.Build();

if (AdminCommandLine.IsCommand(args)) return await AdminCommandLine.RunAsync(args, app.Services);

try
{
    await app.Services.GetRequiredService<ServerInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup").LogCritical(ex, "Server start-up failed");
    throw;
}

app.UseQuantityTrackerPipeline();
await app.RunAsync();
return 0;

/// <summary>Entry point marker for integration tests (WebApplicationFactory).</summary>
public partial class Program;
