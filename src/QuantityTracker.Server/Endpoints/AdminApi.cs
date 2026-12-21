using System.Text;
using Microsoft.Extensions.Options;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.Infrastructure.Services;
using QuantityTracker.Server.Hosting;
using QuantityTracker.Server.Security;
using QuantityTracker.Server.Services;

namespace QuantityTracker.Server.Endpoints;

/// <summary>
/// Administrator API (web console and desktop dashboard). Supervisors: queue, Done, history, export, KPIs.
/// Administrators: everything, including operators, PINs, rooms, sessions, settings, admin users and backups.
/// </summary>
public static class AdminApi
{
    public static void MapAdminApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/admin");

        api.MapPost("/auth/login", async (HttpContext ctx, AdminLoginRequest? body, AdminAuthService auth) =>
        {
            if (body is null) return Results.Json(new ApiError(ErrorCodes.ValidationFailed, "Missing login details."), statusCode: 400);
            var outcome = await auth.LoginAsync(body, ctx.Connection.RemoteIpAddress?.ToString(), ctx.Request.Headers.UserAgent.ToString(), CancellationToken.None);
            if (!outcome.Success) return Results.Json(outcome.Error, statusCode: outcome.StatusCode);
            ctx.Response.Cookies.Append(AuthSchemes.AdminCookie, outcome.Token!, OperatorApi.CookieOptions(outcome.Session!.ExpiresAtUtc));
            return Results.Ok(outcome.Session);
        }).AddEndpointFilter<ClientHeaderFilter>().RequireRateLimiting(OperatorApi.LoginRateLimit).AllowAnonymous();

        // ---- any administrator (Supervisor or Administrator) -------------------------------------------------------
        var sup = api.MapGroup("").RequireAuthorization(AuthSchemes.SupervisorPolicy).AddEndpointFilter<CsrfFilter>();

        sup.MapGet("/auth/me", (HttpContext ctx, IOptions<ServerOptions> o) =>
        {
            var a = Admin(ctx);
            return Results.Ok(new AdminSessionDto(a.SessionId, a.UserName, a.DisplayName, a.Role, a.ExpiresAtUtc, a.CsrfToken, o.Value.Simulation));
        });
        sup.MapPost("/auth/logout", async (HttpContext ctx, AdminAuthService auth) =>
        {
            await auth.LogoutAsync(Admin(ctx).SessionId);
            ctx.Response.Cookies.Delete(AuthSchemes.AdminCookie, OperatorApi.CookieOptions(null));
            return Results.NoContent();
        });

        sup.MapGet("/queue", async (QueueReadService read, CancellationToken ct) => Results.Ok(await read.PendingSnapshotAsync(ct)));
        sup.MapGet("/queue/changes", async (long after, QueueReadService read, CancellationToken ct) => Results.Ok(await read.ChangesAfterAsync(after, ct)));
        sup.MapGet("/kpis", async (string? scope, QueueReadService read, CancellationToken ct) =>
            Results.Ok(await read.KpisAsync(!string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase), ct)));
        sup.MapGet("/submissions", async ([AsParameters] HistoryQuery q, QueueReadService read, CancellationToken ct) => Results.Ok(await read.HistoryAsync(q.ToFilter(), ct)));
        sup.MapGet("/submissions/export.csv", async ([AsParameters] HistoryQuery q, QueueReadService read, CancellationToken ct) =>
        {
            var csv = await read.ExportCsvAsync(q.ToFilter(), ct);
            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray();
            return Results.File(bytes, "text/csv; charset=utf-8", $"QuantityTracker_{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        });
        sup.MapPost("/submissions/{id:long}/done", async (long id, HttpContext ctx, AdminService svc) =>
        {
            var (_, item) = await svc.MarkDoneAsync(id, Admin(ctx).UserName, CancellationToken.None);
            return item is null ? NotFound() : Results.Ok(item);
        });
        sup.MapPost("/submissions/process", async (ProcessSubmissionsRequest body, HttpContext ctx, TradeApiService svc) =>
            Results.Ok(await svc.ProcessAsync(body, Admin(ctx).UserName, CancellationToken.None)));
        // Trades: everyone sees them (dashboard filter and totals); only Administrators create, start and end them.
        sup.MapGet("/trades", async (TradeApiService svc, CancellationToken ct) => Results.Ok(await svc.ListAsync(ct)));
        sup.MapGet("/trades/totals", async (int? tradeId, TradeApiService svc, CancellationToken ct) => Results.Ok(await svc.TotalsAsync(tradeId, ct)));
        sup.MapGet("/trades/operators", async (int? tradeId, TradeApiService svc, CancellationToken ct) => Results.Ok(await svc.OperatorBreakdownAsync(tradeId, ct)));
        sup.MapGet("/trade-fields", (TradeApiService svc) => Results.Ok(svc.Fields()));
        sup.MapGet("/ui-settings", (ISettingsService settings) => Results.Ok(new { rejectEnabled = settings.Current.RejectEnabled }));
        sup.MapGet("/operators/lookup", async (AdminService svc, CancellationToken ct) =>
            Results.Ok((await svc.OperatorsAsync(ct)).Select(o => new { o.Id, o.OperatorNumber, o.Name, o.RoomId })));
        sup.MapGet("/rooms", async (AdminService svc, CancellationToken ct) => Results.Ok(await svc.RoomsAsync(ct)));

        // ---- Administrator role only --------------------------------------------------------------------------------
        var adm = api.MapGroup("").RequireAuthorization(AuthSchemes.AdministratorPolicy).AddEndpointFilter<CsrfFilter>();

        adm.MapPost("/rooms", async (SaveRoomRequest body, HttpContext ctx, AdminService svc) => Results.Ok(await svc.SaveRoomAsync(null, body, Admin(ctx).UserName)));
        adm.MapPut("/rooms/{id:int}", async (int id, SaveRoomRequest body, HttpContext ctx, AdminService svc) => Results.Ok(await svc.SaveRoomAsync(id, body, Admin(ctx).UserName)));

        adm.MapPost("/trades", async (SaveTradeRequest body, HttpContext ctx, TradeApiService svc) => Results.Ok(await svc.CreateAsync(body, Admin(ctx).UserName)));
        adm.MapPut("/trades/{id:int}", async (int id, SaveTradeRequest body, HttpContext ctx, TradeApiService svc) => Results.Ok(await svc.UpdateAsync(id, body, Admin(ctx).UserName)));
        adm.MapDelete("/trades/{id:int}", async (int id, HttpContext ctx, TradeApiService svc) =>
        {
            await svc.DeleteAsync(id, Admin(ctx).UserName);
            return Results.NoContent();
        });
        adm.MapPost("/trades/{id:int}/start", async (int id, HttpContext ctx, TradeApiService svc) => Results.Ok(await svc.StartAsync(id, Admin(ctx).UserName)));
        adm.MapPost("/trades/{id:int}/end", async (int id, HttpContext ctx, TradeApiService svc) => Results.Ok(await svc.CloseAsync(id, Admin(ctx).UserName)));
        adm.MapPut("/trade-fields", async (List<TradeFieldDto> body, HttpContext ctx, TradeApiService svc) => Results.Ok(await svc.SaveFieldsAsync(body, Admin(ctx).UserName)));

        adm.MapGet("/operators", async (AdminService svc, CancellationToken ct) => Results.Ok(await svc.OperatorsAsync(ct)));
        adm.MapPost("/operators", async (SaveOperatorRequest body, HttpContext ctx, AdminService svc) => Results.Ok(await svc.CreateOperatorAsync(body, Admin(ctx).UserName)));
        adm.MapPut("/operators/{id:int}", async (int id, SaveOperatorRequest body, HttpContext ctx, AdminService svc) =>
        {
            await svc.UpdateOperatorAsync(id, body, Admin(ctx).UserName);
            return Results.NoContent();
        });
        adm.MapPost("/operators/{id:int}/room", async (int id, AssignRoomRequest body, HttpContext ctx, AdminService svc) =>
            Results.Ok(new { sessionsEnded = await svc.AssignRoomAsync(id, body.RoomId, Admin(ctx).UserName) }));
        adm.MapPost("/operators/{id:int}/active", async (int id, SetFlagRequest body, HttpContext ctx, AdminService svc) =>
            Results.Ok(new { sessionsEnded = await svc.SetActiveAsync(id, body.Value, Admin(ctx).UserName) }));
        adm.MapPost("/operators/{id:int}/login-enabled", async (int id, SetFlagRequest body, HttpContext ctx, AdminService svc) =>
            Results.Ok(new { sessionsEnded = await svc.SetLoginEnabledAsync(id, body.Value, Admin(ctx).UserName) }));
        adm.MapPost("/operators/{id:int}/pin", async (int id, HttpContext ctx, AdminService svc) => Results.Ok(await svc.IssuePinAsync(id, Admin(ctx).UserName)));
        adm.MapPost("/operators/{id:int}/unlock", async (int id, HttpContext ctx, AdminService svc) =>
            Results.Ok(new { sessionsEnded = await svc.UnlockAsync(id, Admin(ctx).UserName) }));
        adm.MapPost("/operators/{id:int}/revoke-access", async (int id, HttpContext ctx, AdminService svc) =>
            Results.Ok(new { sessionsEnded = await svc.RevokeAccessAsync(id, Admin(ctx).UserName) }));
        adm.MapPost("/operators/{id:int}/force-logout", async (int id, HttpContext ctx, AdminService svc) =>
            Results.Ok(new { sessionsEnded = await svc.ForceLogoutAsync(id, Admin(ctx).UserName) }));

        adm.MapGet("/sessions", async (bool? active, int? operatorId, int? take, AdminService svc, CancellationToken ct) =>
            Results.Ok(await svc.SessionsAsync(active ?? true, operatorId, take ?? 500, ct)));
        adm.MapPost("/sessions/{id:guid}/revoke", async (Guid id, HttpContext ctx, AdminService svc) =>
            await svc.RevokeSessionAsync(id, Admin(ctx).UserName) ? Results.NoContent() : NotFound());
        adm.MapGet("/login-attempts", async (bool? failedOnly, int? operatorId, int? take, AdminService svc, CancellationToken ct) =>
            Results.Ok(await svc.LoginAttemptsAsync(failedOnly ?? false, operatorId, take ?? 300, ct)));
        adm.MapGet("/audit", async (int? take, AdminService svc, CancellationToken ct) => Results.Ok(await svc.AuditAsync(take ?? 500, ct)));

        adm.MapGet("/settings", (AdminService svc) => Results.Ok(svc.GetSettings()));
        adm.MapPut("/settings", async (ServerSettingsDto body, HttpContext ctx, AdminService svc) => Results.Ok(await svc.SaveSettingsAsync(body, Admin(ctx).UserName)));

        adm.MapGet("/admin-users", async (AdminService svc, CancellationToken ct) => Results.Ok(await svc.AdminUsersAsync(ct)));
        adm.MapPost("/admin-users", async (SaveAdminUserRequest body, HttpContext ctx, AdminAuthService auth) =>
        {
            var u = await auth.CreateAsync(body.UserName ?? "", body.DisplayName ?? "", body.Role ?? AdminRoles.Supervisor, body.Password ?? "", Admin(ctx).UserName);
            return Results.Ok(new AdminUserDto(u.Id, u.UserName, u.DisplayName, u.Role, u.IsActive, null));
        });
        adm.MapPut("/admin-users/{id:int}", async (int id, SaveAdminUserRequest body, HttpContext ctx, AdminAuthService auth) =>
        {
            await auth.UpdateAsync(id, body.DisplayName, body.Role, body.Password, body.IsActive, Admin(ctx).UserName);
            return Results.NoContent();
        });

        adm.MapGet("/metrics", (LatencyMetrics metrics, SubmissionCoordinator coordinator) =>
            Results.Ok(new { queueDepth = coordinator.QueueDepth, latencies = metrics.Snapshot() }));
        adm.MapPost("/metrics/reset", (LatencyMetrics metrics) =>
        {
            metrics.Reset();
            return Results.NoContent();
        });
        adm.MapPost("/backup", async (BackupService backup, IOptions<ServerOptions> o, HttpContext ctx, ILoggerFactory lf) =>
        {
            var path = await backup.BackupAsync(o.Value.BackupDirectory);
            lf.CreateLogger("Backup").LogInformation("Manual backup by {Admin}: {Path}", Admin(ctx).UserName, path);
            return Results.Ok(new BackupResultDto(path, new FileInfo(path).Length));
        });
    }

    private static AuthenticatedAdmin Admin(HttpContext ctx) => ctx.Features.Get<AuthenticatedAdmin>() ?? throw new InvalidOperationException("No authenticated administrator");

    private static IResult NotFound() => Results.Json(new ApiError(ErrorCodes.NotFound, "Not found."), statusCode: 404);

    /// <param name="NoTrade">true = only entries recorded before trades existed.</param>
    public sealed record HistoryQuery(DateOnly? From, DateOnly? To, int? OperatorId, int? RoomId, string? Status, string? Search, long? Before, int? Take, int? TradeId, bool? NoTrade)
    {
        public HistoryFilter ToFilter() => new()
        {
            From = From, To = To, OperatorId = OperatorId, RoomId = RoomId, Status = Status, Search = Search, BeforeSequence = Before, Take = Take ?? 200,
            TradeId = TradeId, WithoutTrade = NoTrade ?? false,
        };
    }
}

public static class HealthApi
{
    public static void MapHealthApi(this WebApplication app)
    {
        app.MapGet("/health/live", () => Results.Ok(new { status = "alive" })).AllowAnonymous();
        app.MapGet("/health/ready", async (AppDbContextFactory factory, SubmissionCoordinator coordinator, IOptions<ServerOptions> o, IClock clock) =>
        {
            var dbOk = false;
            long last = 0;
            try
            {
                await using var db = factory.CreateDbContext();
                last = await FcfsSequenceAllocator.GetLastAsync(db);
                dbOk = true;
            }
            catch
            {
                // reported below
            }
            var ok = dbOk && coordinator.IsAccepting;
            var dto = new HealthDto(ok ? "ready" : "unavailable", dbOk, last, coordinator.QueueDepth, coordinator.IsAccepting,
                typeof(HealthApi).Assembly.GetName().Version?.ToString() ?? "?", o.Value.Simulation, clock.UtcNow);
            return Results.Json(dto, statusCode: ok ? 200 : 503);
        }).AllowAnonymous();
    }
}
