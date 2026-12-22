using Microsoft.EntityFrameworkCore;
using Npgsql;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Security;
using QuantityTracker.Central.Services;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Central.Endpoints;

public sealed record MeView(int Id, string Email, Role Role, int? RegionId, int? RoomId);
public sealed record AuditView(long Id, DateTime AtUtc, string Actor, string Action, string Target, string? Before, string? After, string? Pc, int? RegionId);

public static class SetupApi
{
    public static void MapSetupApi(this WebApplication app)
    {
        app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/me", (HttpContext h) =>
        {
            var a = Actor.From(h);
            return new MeView(a.UserId, a.Email, a.Role, a.RegionId, a.RoomId);
        });

        api.MapGet("/regions", (HttpContext h, SetupService s, CancellationToken ct) => s.ListRegionsAsync(Actor.From(h), ct));
        api.MapPost("/regions", async (HttpContext h, SetupService s, RegionInput i, CancellationToken ct) =>
            Created("regions", await s.CreateRegionAsync(Actor.From(h), i, ct), r => r.Id));
        api.MapPut("/regions/{id:int}/name", (HttpContext h, SetupService s, int id, RenameInput i, CancellationToken ct) =>
            s.RenameRegionAsync(Actor.From(h), id, i, ct));
        api.MapPut("/regions/{id:int}/status", (HttpContext h, SetupService s, int id, StatusInput i, CancellationToken ct) =>
            s.SetRegionStatusAsync(Actor.From(h), id, i, ct));

        api.MapGet("/rooms", (HttpContext h, SetupService s, CancellationToken ct) => s.ListRoomsAsync(Actor.From(h), ct));
        api.MapPost("/rooms", async (HttpContext h, SetupService s, RoomInput i, CancellationToken ct) =>
            Created("rooms", await s.CreateRoomAsync(Actor.From(h), i, ct), r => r.Id));
        api.MapPut("/rooms/{id:int}/name", (HttpContext h, SetupService s, int id, RenameInput i, CancellationToken ct) =>
            s.RenameRoomAsync(Actor.From(h), id, i, ct));
        api.MapPut("/rooms/{id:int}/status", (HttpContext h, SetupService s, int id, StatusInput i, CancellationToken ct) =>
            s.SetRoomStatusAsync(Actor.From(h), id, i, ct));
        api.MapPut("/rooms/{id:int}/trade-group", (HttpContext h, SetupService s, int id, AssignRoomInput i, CancellationToken ct) =>
            s.AssignRoomAsync(Actor.From(h), id, i, ct));

        api.MapGet("/trade-groups", (HttpContext h, SetupService s, CancellationToken ct) => s.ListTradeGroupsAsync(Actor.From(h), ct));
        api.MapPost("/trade-groups", async (HttpContext h, SetupService s, TradeGroupInput i, CancellationToken ct) =>
            Created("trade-groups", await s.CreateTradeGroupAsync(Actor.From(h), i, ct), g => g.Id));

        api.MapPost("/trade-groups/{id:int}/submit", (HttpContext h, SubmitService s, int id, SubmitInput i, CancellationToken ct) =>
            s.SubmitAsync(Actor.From(h), id, i, ct));

        api.MapGet("/users", (HttpContext h, SetupService s, CancellationToken ct) => s.ListUsersAsync(Actor.From(h), ct));
        api.MapPost("/users", async (HttpContext h, SetupService s, UserInput i, CancellationToken ct) =>
            Created("users", await s.CreateUserAsync(Actor.From(h), i, ct), u => u.Id));
        api.MapPut("/users/{id:int}/status", (HttpContext h, SetupService s, int id, StatusInput i, CancellationToken ct) =>
            s.SetUserStatusAsync(Actor.From(h), id, i, ct));

        api.MapGet("/audit", async (HttpContext h, CentralDbContext db, long? before, int? take, CancellationToken ct) =>
        {
            var a = Actor.From(h);
            if (!Access.CanReadAudit(a)) throw new ForbiddenException("Room admins do not read the audit log.");
            var q = db.AuditLog.AsNoTracking();
            if (!a.IsGlobal) q = q.Where(x => x.RegionId == a.RegionId);
            if (before is { } b) q = q.Where(x => x.Id < b);
            return await q.OrderByDescending(x => x.Id).Take(Math.Clamp(take ?? 100, 1, 500))
                .Select(x => new AuditView(x.Id, x.AtUtc, x.Actor, x.Action, x.Target, x.Before, x.After, x.Pc, x.RegionId))
                .ToListAsync(ct);
        });
    }

    private static IResult Created<T>(string path, T value, Func<T, long> id) => Results.Created($"/api/{path}/{id(value)}", value);
}

/// <summary>Turns domain errors into ProblemDetails: 400 invalid, 401, 403, 404, 409 duplicate.</summary>
public sealed class ErrorMapping(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http)
    {
        try
        {
            await next(http);
        }
        catch (SubmitBlockedException e) when (!http.Response.HasStarted)
        {
            http.Response.Clear();
            await Results.Problem(detail: e.Message, statusCode: 409, title: "Submit blocked",
                extensions: new Dictionary<string, object?> { ["blockedRooms"] = e.Rooms }).ExecuteAsync(http);
        }
        catch (Exception e) when (Map(e) is { } status && !http.Response.HasStarted)
        {
            http.Response.Clear();
            await Results.Problem(detail: status == 409 && e is DbUpdateException ? "That already exists." : e.Message, statusCode: status)
                .ExecuteAsync(http);
        }
    }

    private static int? Map(Exception e) => e switch
    {
        DomainValidationException => 400,
        BadHttpRequestException => 400,
        UnauthorizedException => 401,
        UnauthorizedSignInException => 401,
        ForbiddenException => 403,
        NotFoundException => 404,
        ConflictException => 409,
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } } => 409,
        _ => null,
    };
}
