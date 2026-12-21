using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.Infrastructure.Services;
using QuantityTracker.Server.Endpoints;
using QuantityTracker.Server.Security;
using QuantityTracker.Server.Services;
using Serilog;

namespace QuantityTracker.Server.Hosting;

public static class ServerComposition
{
    public const string ServiceName = "QuantityTrackerServer";

    /// <summary>Accepts the friendly switches (--simulation, --data-dir X) and turns them into configuration keys.</summary>
    public static string[] NormalizeArgs(string[] args)
    {
        var result = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a.Equals("--simulation", StringComparison.OrdinalIgnoreCase)) result.Add($"--{ServerOptions.Section}:Simulation=true");
            else if (a.Equals("--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) result.Add($"--{ServerOptions.Section}:DataDirectory={args[++i]}");
            else if (a == "--password-stdin") { }
            else if (a == "--role") i++;
            else if (a.StartsWith("--", StringComparison.Ordinal))
            {
                // "--key value" → "--key=value" so values (e.g. --urls https://...) are never dropped
                if (!a.Contains('=') && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) result.Add($"{a}={args[++i]}");
                else result.Add(a);
            }
        }
        return result.ToArray();
    }

    public static void AddQuantityTrackerServer(this IServiceCollection s, IConfiguration configuration)
    {
        s.Configure<ServerOptions>(configuration.GetSection(ServerOptions.Section));
        s.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));

        s.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<ServerOptions>>().Value;
            var root = string.IsNullOrWhiteSpace(o.DataDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "QuantityTracker", "Server")
                : o.DataDirectory;
            return AppPaths.Create(root, o.Simulation);
        });
        s.AddSingleton(sp => new RuntimeContext(sp.GetRequiredService<IOptions<ServerOptions>>().Value.Simulation, "server"));
        s.AddSingleton<IClock, SystemClock>();
        s.AddSingleton<AppEvents>();

        // Data: one database, one serialized writer.
        s.AddSingleton(sp => new AppDbContextFactory(sp.GetRequiredService<AppPaths>().DatabasePath, sp.GetServices<IInterceptor>().ToArray()));
        s.AddSingleton<IDbContextFactory<AppDbContext>>(sp => sp.GetRequiredService<AppDbContextFactory>());
        s.AddSingleton<DbWriteQueue>();
        s.AddSingleton<ISettingsService, SettingsService>();
        s.AddSingleton<NetworkSettingsService>();
        s.AddSingleton<BackupService>();

        s.AddSingleton(sp => new SecretHasher(Math.Max(1000, sp.GetRequiredService<IOptions<ServerOptions>>().Value.HashIterations)));
        s.AddSingleton<LatencyMetrics>();
        s.AddSingleton<QueueBroadcaster>();
        s.AddHostedService(sp => sp.GetRequiredService<QueueBroadcaster>());
        s.AddSingleton<OperatorSessionService>();
        s.AddSingleton<AdminAuthService>();
        s.AddSingleton<AdminService>();
        s.AddSingleton<ITradeService, TradeService>();
        s.AddSingleton<TradeApiService>();
        s.AddSingleton<QueueReadService>();
        s.AddSingleton<SubmissionCoordinator>();
        s.AddHostedService(sp => sp.GetRequiredService<SubmissionCoordinator>());
        s.AddHostedService<SessionSweeper>();
        s.AddHostedService<ScheduledBackupService>();
        s.AddSingleton<SingleInstanceLock>();
        s.AddSingleton<SimulationSeeder>();
        s.AddSingleton<ServerInitializer>();

        s.AddAuthentication()
            .AddScheme<SessionAuthOptions, OperatorSessionHandler>(AuthSchemes.Operator, _ => { })
            .AddScheme<SessionAuthOptions, AdminSessionHandler>(AuthSchemes.Admin, _ => { });
        s.AddAuthorizationBuilder()
            .AddPolicy(OperatorApi.OperatorPolicy, p => p.AddAuthenticationSchemes(AuthSchemes.Operator).RequireAuthenticatedUser())
            .AddPolicy(AuthSchemes.SupervisorPolicy, p => p.AddAuthenticationSchemes(AuthSchemes.Admin).RequireRole(AdminRoles.Administrator, AdminRoles.Supervisor))
            .AddPolicy(AuthSchemes.AdministratorPolicy, p => p.AddAuthenticationSchemes(AuthSchemes.Admin).RequireRole(AdminRoles.Administrator));

        s.AddSignalR(o =>
        {
            o.KeepAliveInterval = TimeSpan.FromSeconds(10);
            o.ClientTimeoutInterval = TimeSpan.FromSeconds(30);
        });

        s.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = async (ctx, ct) =>
                await ctx.HttpContext.Response.WriteAsJsonAsync(new ApiError(ErrorCodes.RateLimited, "Too many login attempts from this device. Wait a minute."), ct);
            o.AddPolicy(OperatorApi.LoginRateLimit, http =>
            {
                var limit = http.RequestServices.GetRequiredService<IOptions<ServerOptions>>().Value.LoginAttemptsPerMinutePerIp;
                return RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "in-process",
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, limit), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
            });
        });
        s.AddHsts(o => o.MaxAge = TimeSpan.FromDays(30));
    }

    public static void ConfigureSerilog(IServiceProvider sp, LoggerConfiguration lc)
    {
        var paths = sp.GetRequiredService<AppPaths>();
        var o = sp.GetRequiredService<IOptions<ServerOptions>>().Value;
        lc.MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Mode", o.Simulation ? "Simulation" : "Production")
            .WriteTo.Console()
            .WriteTo.File(Path.Combine(paths.LogDir, o.Simulation ? "server-simulation-.log" : "server-.log"),
                rollingInterval: RollingInterval.Day, retainedFileCountLimit: 90,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}");
    }

    public static void UseQuantityTrackerPipeline(this WebApplication app)
    {
        app.UseApiErrors();
        app.UseMiddleware<NetworkAllowListMiddleware>();
        app.UseMiddleware<SecurityHeadersMiddleware>();
        if (!app.Environment.IsDevelopment()) app.UseHsts();
        app.UseHttpsRedirection();
        // Logs method, path, status and timing only: never bodies, cookies or headers (no PINs, no tokens).
        app.UseSerilogRequestLogging(o =>
        {
            o.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0} ms";
            o.GetLevel = (ctx, _, ex) => ex is not null || ctx.Response.StatusCode >= 500 ? Serilog.Events.LogEventLevel.Error
                : ctx.Request.Path.StartsWithSegments("/health") ? Serilog.Events.LogEventLevel.Verbose : Serilog.Events.LogEventLevel.Debug;
        });
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
        });
        app.UseRouting();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapHealthApi();
        app.MapOperatorApi();
        app.MapAdminApi();
        app.MapHub<QueueHub>(HubEvents.HubPath);
        app.MapGet("/admin", () => Results.Redirect("/admin/")).AllowAnonymous();
        app.MapFallback("/api/{**rest}", () => Results.Json(new ApiError(ErrorCodes.NotFound, "Not found."), statusCode: 404));
    }
}
