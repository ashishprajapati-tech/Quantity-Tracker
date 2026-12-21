using System.Text.Json;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Input;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Server.Security;
using QuantityTracker.Server.Services;

namespace QuantityTracker.Server.Endpoints;

/// <summary>Operator (web) API. Operator and room are ALWAYS taken from the authenticated server-side session.</summary>
public static class OperatorApi
{
    public const string OperatorPolicy = "Operator";
    public const string LoginRateLimit = "login";

    public static void MapOperatorApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapPost("/auth/login", LoginAsync).AddEndpointFilter<ClientHeaderFilter>().RequireRateLimiting(LoginRateLimit).AllowAnonymous();

        var op = api.MapGroup("").RequireAuthorization(OperatorPolicy).AddEndpointFilter<CsrfFilter>();
        // Resume: a page load with a still-valid session cookie gets its session back (no second session is created).
        op.MapGet("/session", async (HttpContext ctx, OperatorSessionService svc, TradeApiService trades, Microsoft.Extensions.Options.IOptions<Hosting.ServerOptions> options, IClock clock) =>
        {
            var o = Current(ctx);
            return Results.Ok(new OperatorSessionDto(o.SessionId, o.OperatorId, o.OperatorNumber, o.OperatorName, o.RoomId, o.RoomCode, o.RoomName, o.ExpiresAtUtc,
                o.CsrfToken, svc.Policy(), options.Value.Simulation, clock.UtcNow, await trades.OperatorViewAsync(ctx.RequestAborted)));
        });
        op.MapPost("/session/heartbeat", async (HttpContext ctx, OperatorSessionService svc, TradeApiService trades, IClock clock) =>
        {
            var o = Current(ctx);
            await svc.TouchAsync(o.SessionId, clock.UtcNow);
            return Results.Ok(new HeartbeatDto(clock.UtcNow, o.ExpiresAtUtc, await trades.OperatorViewAsync(ctx.RequestAborted)));
        });
        // Polled by the page while it waits for a trade to start (cheaper than a heartbeat: no session write).
        op.MapGet("/trade", async (TradeApiService trades, HttpContext ctx) => Results.Ok(await trades.OperatorViewAsync(ctx.RequestAborted)));
        op.MapPost("/auth/logout", async (HttpContext ctx, OperatorSessionService svc) =>
        {
            await svc.EndAsync(Current(ctx).SessionId, SessionState.LoggedOut, "Logged out", Current(ctx).OperatorNumber);
            ctx.Response.Cookies.Delete(AuthSchemes.OperatorCookie, CookieOptions(null));
            return Results.NoContent();
        });
        op.MapPost("/submissions", SubmitAsync);
        op.MapGet("/submissions/{requestId:guid}", async (Guid requestId, HttpContext ctx, QueueReadService read) =>
            await read.FindForOperatorAsync(Current(ctx).OperatorId, requestId, ctx.RequestAborted) is { } r
                ? Results.Ok(r)
                : Results.Json(new ApiError(ErrorCodes.NotFound, "Not recorded."), statusCode: 404));
        op.MapGet("/me/summary", async (HttpContext ctx, QueueReadService read) => Results.Ok(await read.OperatorSummaryAsync(Current(ctx).OperatorId, ctx.RequestAborted)));
    }

    private static AuthenticatedOperator Current(HttpContext ctx) =>
        ctx.Features.Get<AuthenticatedOperator>() ?? throw new InvalidOperationException("No authenticated operator");

    private static async Task<IResult> LoginAsync(HttpContext ctx, OperatorLoginRequest? body, OperatorSessionService svc, TradeApiService trades)
    {
        if (body is null) return Results.Json(new ApiError(ErrorCodes.ValidationFailed, "Missing login details."), statusCode: 400);
        ctx.Request.Cookies.TryGetValue(AuthSchemes.DeviceCookie, out var deviceKey);
        if (string.IsNullOrEmpty(deviceKey) || deviceKey.Length > 100)
        {
            deviceKey = Tokens.New();
            ctx.Response.Cookies.Append(AuthSchemes.DeviceCookie, deviceKey, CookieOptions(DateTimeOffset.UtcNow.AddDays(400)));
        }
        ctx.Request.Cookies.TryGetValue(AuthSchemes.OperatorCookie, out var existing);
        var outcome = await svc.LoginAsync(body, new LoginClient(deviceKey, existing, ctx.Connection.RemoteIpAddress?.ToString(), ctx.Request.Headers.UserAgent.ToString()), CancellationToken.None);
        if (!outcome.Success) return Results.Json(outcome.Error, statusCode: outcome.StatusCode);
        ctx.Response.Cookies.Append(AuthSchemes.OperatorCookie, outcome.Token!, CookieOptions(outcome.Session!.ExpiresAtUtc));
        return Results.Ok(outcome.Session with { Trade = await trades.OperatorViewAsync(CancellationToken.None) });
    }

    private static async Task<IResult> SubmitAsync(HttpContext ctx, SubmissionCoordinator coordinator, ISettingsService settings)
    {
        var o = Current(ctx);
        Guid requestId;
        string? text;
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Bad(ErrorCodes.ValidationFailed, "Invalid request.");
            if (!root.TryGetProperty("requestId", out var rid) || rid.ValueKind != JsonValueKind.String || !Guid.TryParse(rid.GetString(), out requestId) || requestId == Guid.Empty)
                return Bad(ErrorCodes.InvalidRequestId, "Missing or invalid request ID.");
            // Exactly what was typed: a JSON number is taken as its literal text ("2.5", "1e3" are then refused).
            text = root.TryGetProperty("quantity", out var q) ? q.ValueKind switch
            {
                JsonValueKind.String => q.GetString(),
                JsonValueKind.Number => q.GetRawText(),
                _ => null,
            } : null;
            // Any operator/room fields in the body are ignored by design: identity comes from the session only.
        }
        catch (JsonException)
        {
            return Bad(ErrorCodes.ValidationFailed, "Invalid request.");
        }

        var validation = QuantityValidator.Validate(text?.Trim(), settings.Current.MaxQuantity, allowZero: false);
        if (!validation.IsValid)
        {
            var message = validation.Error == QuantityValidator.EmptyInput ? "Enter a quantity." : validation.Error!;
            return Bad(ErrorCodes.InvalidQuantity, message);
        }

        // Admission. From here on the commit is independent of this HTTP request (a disconnect does not cancel it).
        var result = await coordinator.SubmitAsync(new SubmissionCommand(requestId, validation.Quantity, o));
        if (result.StatusCode == 503) ctx.Response.Headers.RetryAfter = "1";
        return result.Receipt is not null
            ? Results.Json(result.Receipt, statusCode: result.StatusCode)
            : Results.Json(result.Error, statusCode: result.StatusCode);
    }

    private static IResult Bad(string code, string message) => Results.Json(new ApiError(code, message), statusCode: 400);

    internal static CookieOptions CookieOptions(DateTimeOffset? expires) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        Expires = expires,
        IsEssential = true,
    };
}
