using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Server.Services;

namespace QuantityTracker.Server.Tests;

public class AuthAndSessionTests
{
    // Scenario 3: two login attempts for the same operator
    [Fact]
    public async Task Second_device_is_refused_with_the_exact_message()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var phoneA = await host.LoginAsync(op);

        var (res, phoneB) = await host.TryLoginAsync(op);
        Assert.Null(phoneB);
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        var error = await res.ErrorAsync();
        Assert.Equal(ErrorCodes.AlreadyLoggedIn, error.Code);
        Assert.Equal("Operator already logged in on another device. Contact the administrator to release the session.", error.Message);

        // Phone A is unaffected.
        Assert.Equal(HttpStatusCode.OK, (await phoneA.HeartbeatAsync()).StatusCode);
        await phoneA.SubmitAsync(5);
    }

    [Fact]
    public async Task Concurrent_logins_for_one_operator_produce_exactly_one_session()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        for (var round = 0; round < 3; round++)
        {
            var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => host.TryLoginAsync(op)));
            var winners = attempts.Where(a => a.Client is not null).ToList();
            Assert.Single(winners);
            Assert.All(attempts.Where(a => a.Client is null), a => Assert.Equal(HttpStatusCode.Conflict, a.Response.StatusCode));
            Assert.Equal(1, await host.QueryAsync(db => db.OperatorSessions.CountAsync(s => s.OperatorId == op.Id && s.State == SessionState.Active)));
            await winners[0].Client!.LogoutAsync();
        }
    }

    [Fact]
    public async Task Database_refuses_a_second_active_session_even_without_the_service()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        await host.LoginAsync(op);
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => host.QueryAsync(async db =>
        {
            db.OperatorSessions.Add(new OperatorSession
            {
                Id = Guid.NewGuid(), OperatorId = op.Id, RoomId = op.RoomId, TokenHash = Guid.NewGuid().ToString("N"), CsrfToken = "x",
                CreatedAtUtc = DateTime.UtcNow, LastSeenAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow.AddHours(1), State = SessionState.Active,
            });
            return await db.SaveChangesAsync();
        }));
        Assert.Contains("UNIQUE", ex.InnerException?.Message ?? "");
    }

    [Fact]
    public async Task Same_browser_resumes_and_temporary_disconnection_does_not_release_the_login()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var browser = host.NewBrowser();
        var a = await host.LoginAsync(op, browser);

        // Wi-Fi drop for 10 minutes (< stale window of 30): another device is still refused...
        host.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(HttpStatusCode.Conflict, (await host.TryLoginAsync(op)).Response.StatusCode);
        // ...and the same browser simply resumes its existing session (page reload / phone wake).
        var resumed = await browser.GetFromJsonAsync<OperatorSessionDto>("/api/session");
        Assert.Equal(a.Session.SessionId, resumed!.SessionId);
        await a.SubmitAsync(3);

        // Same browser logging in again (e.g. cookie lost but device cookie kept) replaces the session with a NEW id.
        var again = await host.LoginAsync(op, browser);
        Assert.NotEqual(a.Session.SessionId, again.Session.SessionId);
        var states = await host.QueryAsync(db => db.OperatorSessions.Where(s => s.OperatorId == op.Id).Select(s => s.State).ToListAsync());
        Assert.Equal(1, states.Count(s => s == SessionState.Active));
        Assert.Contains(SessionState.Replaced, states);
    }

    // Scenario 4: expired sessions (stale and absolute)
    [Fact]
    public async Task Stale_and_expired_sessions_end_and_free_the_operator()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(2);
        var a = await host.LoginAsync(ops[0]);

        host.Clock.Advance(TimeSpan.FromMinutes(31)); // no heartbeat for longer than SessionStaleMinutes (30)
        var res = await a.SubmitRawAsync(Guid.NewGuid(), "5");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Equal(ErrorCodes.SessionExpired, (await res.ErrorAsync()).Code);
        var other = await host.LoginAsync(ops[0]); // another device may log in now
        Assert.Empty(await host.AllSubmissionsAsync());

        // Absolute lifetime (12 h) even with regular heartbeats
        for (var i = 0; i < 12 * 4; i++)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(15));
            if ((await other.HeartbeatAsync()).StatusCode != HttpStatusCode.OK) break;
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.HeartbeatAsync()).StatusCode);

        // The sweeper ends stale sessions nobody is using any more
        var b = await host.LoginAsync(ops[1]);
        host.Clock.Advance(TimeSpan.FromMinutes(45));
        var expired = await host.Get<OperatorSessionService>().SweepAsync();
        Assert.Contains(ops[1].Id, expired);
        Assert.Equal(0, await host.QueryAsync(db => db.OperatorSessions.CountAsync(s => s.State == SessionState.Active)));
    }

    // Scenario 5: admin force logout
    [Fact]
    public async Task Admin_force_logout_ends_the_session_immediately_and_releases_the_operator()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var phone = await host.LoginAsync(op);
        var admin = await host.AdminAsync();

        var active = await admin.GetAsync<List<SessionAdminDto>>("/api/admin/sessions?active=true");
        var s = Assert.Single(active);
        Assert.Equal(op.Number, s.OperatorNumber);
        (await admin.PostAsync($"/api/admin/sessions/{s.Id}/revoke", new { })).EnsureSuccessStatusCode();

        var res = await phone.SubmitRawAsync(Guid.NewGuid(), "5");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Equal(ErrorCodes.SessionRevoked, (await res.ErrorAsync()).Code);
        Assert.Empty(await host.AllSubmissionsAsync());

        var phoneB = await host.LoginAsync(op); // released
        (await admin.PostAsync($"/api/admin/operators/{op.Id}/force-logout", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await phoneB.HeartbeatAsync()).StatusCode);
        var history = await admin.GetAsync<List<SessionAdminDto>>($"/api/admin/sessions?active=false&operatorId={op.Id}");
        Assert.All(history, h => Assert.Equal("Revoked", h.State));
        Assert.All(history, h => Assert.NotNull(h.EndedAtUtc));
    }

    [Fact]
    public async Task Revocation_between_admission_and_commit_is_not_recorded()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var phone = await host.LoginAsync(op);
        await phone.SubmitAsync(1); // warm-up

        // Hold the writer with an unrelated admin write so the submission waits in the queue, then revoke ahead of it.
        var writer = host.Get<QuantityTracker.Infrastructure.Data.DbWriteQueue>();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = writer.EnqueueAsync(async (_, _) => await hold.Task);
        var revoke = host.Get<AdminService>().ForceLogoutAsync(op.Id, "test"); // queued before the submission
        await Task.Delay(50);
        var submit = phone.SubmitRawAsync(Guid.NewGuid(), "5");
        await Task.Delay(100);
        hold.SetResult();
        await blocker;
        await revoke;
        var res = await submit;
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Single(await host.AllSubmissionsAsync());
    }

    // Scenario 16: operator PIN reset
    [Fact]
    public async Task Pin_reset_invalidates_the_old_pin_and_ends_sessions_and_pins_are_never_stored_or_logged()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var phone = await host.LoginAsync(op);
        var admin = await host.AdminAsync();

        var res = await admin.PostAsync($"/api/admin/operators/{op.Id}/pin", new { });
        var issued = (await res.Content.ReadFromJsonAsync<PinIssuedDto>())!;
        Assert.Equal(6, issued.Pin.Length);
        Assert.NotEqual(op.Pin, issued.Pin);
        Assert.Equal(1, issued.SessionsRevoked);

        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.HeartbeatAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.TryLoginAsync(op)).Response.StatusCode); // old PIN
        var ok = await host.LoginAsync(op with { Pin = issued.Pin });
        await ok.SubmitAsync(1);

        // Not in the database (only a salted hash), and not in the logs
        var cred = await host.QueryAsync(db => db.OperatorCredentials.SingleAsync(c => c.OperatorId == op.Id));
        Assert.StartsWith("pbkdf2-sha256$", cred.PinHash);
        Assert.DoesNotContain(issued.Pin, cred.PinHash);
        await host.Get<QuantityTracker.Infrastructure.Data.DbWriteQueue>().FlushAsync();
        var dbBytes = await ReadAllSharedAsync(Path.Combine(host.DataDir, "Data", "quantitytracker.db"));
        var walBytes = await ReadAllSharedAsync(Path.Combine(host.DataDir, "Data", "quantitytracker.db-wal"));
        Assert.DoesNotContain(issued.Pin, dbBytes + walBytes);
        var logs = string.Concat(Directory.GetFiles(Path.Combine(host.DataDir, "Logs")).Select(f => ReadAllSharedAsync(f).Result));
        Assert.DoesNotContain(issued.Pin, logs);
        Assert.DoesNotContain(op.Pin, logs);
    }

    private static async Task<string> ReadAllSharedAsync(string path)
    {
        if (!File.Exists(path)) return "";
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        await fs.CopyToAsync(ms);
        return System.Text.Encoding.Latin1.GetString(ms.ToArray());
    }

    // Scenario 17: operator room reassignment
    [Fact]
    public async Task Room_reassignment_ends_the_session_requires_the_new_room_and_keeps_history()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1, rooms: 2))[0]; // in R1
        var phone = await host.LoginAsync(op);
        await phone.SubmitAsync(11);
        var admin = await host.AdminAsync();
        var rooms = await admin.GetAsync<List<RoomDto>>("/api/admin/rooms");
        var r2 = rooms.Single(r => r.Code == "R2");

        (await admin.PostAsync($"/api/admin/operators/{op.Id}/room", new AssignRoomRequest(r2.Id))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.SubmitRawAsync(Guid.NewGuid(), "12")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.TryLoginAsync(op)).Response.StatusCode); // old room
        var moved = await host.LoginAsync(op with { RoomCode = "R2" });
        await moved.SubmitAsync(13);

        var rows = await host.AllSubmissionsAsync();
        Assert.Equal(["Room 1", "Room 2"], rows.Select(r => r.LocationSnapshot));
        Assert.Equal([op.RoomId, r2.Id], rows.Select(r => r.RoomId));
    }

    [Fact]
    public async Task Wrong_pins_lock_the_operator_out_and_attempts_are_visible_to_the_admin()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await host.TryLoginAsync(op, pin: "000001")).Response.StatusCode);
        var fifth = await host.TryLoginAsync(op, pin: "000001");
        Assert.Equal((HttpStatusCode)423, fifth.Response.StatusCode);
        // locked: even the correct PIN is refused
        Assert.Equal((HttpStatusCode)423, (await host.TryLoginAsync(op)).Response.StatusCode);

        var admin = await host.AdminAsync();
        var attempts = await admin.GetAsync<List<LoginAttemptDto>>("/api/admin/login-attempts?failedOnly=true");
        Assert.True(attempts.Count(a => a.OperatorId == op.Id) >= 6);
        Assert.All(attempts, a => Assert.DoesNotContain("000001", a.Reason + a.Identifier + a.RoomCode));

        (await admin.PostAsync($"/api/admin/operators/{op.Id}/unlock", new { })).EnsureSuccessStatusCode();
        await host.LoginAsync(op);
    }

    [Fact]
    public async Task Lockout_expires_after_the_configured_time()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        for (var i = 0; i < 5; i++) await host.TryLoginAsync(op, pin: "000001");
        Assert.Equal((HttpStatusCode)423, (await host.TryLoginAsync(op)).Response.StatusCode);
        host.Clock.Advance(TimeSpan.FromMinutes(16));
        await host.LoginAsync(op);
    }

    [Fact]
    public async Task Unknown_room_operator_or_wrong_room_give_the_same_generic_error()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(2))[0];
        var cases = new[]
        {
            await host.TryLoginAsync(op, room: "NOPE"),
            await host.TryLoginAsync(op with { Number = "999" }),
            await host.TryLoginAsync(op, room: "R2"),
            await host.TryLoginAsync(op, pin: "12"),
        };
        foreach (var (res, _) in cases)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.Equal("Invalid room, operator number or PIN.", (await res.ErrorAsync()).Message);
        }
    }

    [Fact]
    public async Task Disabled_deactivated_revoked_and_expired_pins_cannot_log_in()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(4);
        var admin = await host.AdminAsync();
        var phone = await host.LoginAsync(ops[0]);

        (await admin.PostAsync($"/api/admin/operators/{ops[0].Id}/login-enabled", new SetFlagRequest(false))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.HeartbeatAsync()).StatusCode);
        Assert.Equal(ErrorCodes.LoginDisabled, (await (await host.TryLoginAsync(ops[0])).Response.ErrorAsync()).Code);
        (await admin.PostAsync($"/api/admin/operators/{ops[0].Id}/login-enabled", new SetFlagRequest(true))).EnsureSuccessStatusCode();
        await host.LoginAsync(ops[0]);

        (await admin.PostAsync($"/api/admin/operators/{ops[1].Id}/active", new SetFlagRequest(false))).EnsureSuccessStatusCode();
        Assert.Equal(ErrorCodes.LoginDisabled, (await (await host.TryLoginAsync(ops[1])).Response.ErrorAsync()).Code);

        (await admin.PostAsync($"/api/admin/operators/{ops[2].Id}/revoke-access", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.TryLoginAsync(ops[2])).Response.StatusCode);

        var s = await admin.GetAsync<ServerSettingsDto>("/api/admin/settings");
        (await admin.PutAsync("/api/admin/settings", s with { PinExpiryDays = 30 })).EnsureSuccessStatusCode();
        var pin = (await (await admin.PostAsync($"/api/admin/operators/{ops[3].Id}/pin", new { })).Content.ReadFromJsonAsync<PinIssuedDto>())!;
        Assert.NotNull(pin.ExpiresAtUtc);
        host.Clock.Advance(TimeSpan.FromDays(31));
        Assert.Equal(ErrorCodes.PinExpired, (await (await host.TryLoginAsync(ops[3] with { Pin = pin.Pin })).Response.ErrorAsync()).Code);
    }

    [Fact]
    public async Task State_changes_require_the_csrf_token_and_login_requires_the_client_header()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var phone = await host.LoginAsync(op);

        var noToken = await phone.Http.PostAsJsonAsync("/api/submissions", new SubmitQuantityRequest(Guid.NewGuid(), "5"));
        Assert.Equal(HttpStatusCode.Forbidden, noToken.StatusCode);
        Assert.Equal(ErrorCodes.CsrfFailed, (await noToken.ErrorAsync()).Code);
        using var wrong = new HttpRequestMessage(HttpMethod.Post, "/api/submissions") { Content = JsonContent.Create(new SubmitQuantityRequest(Guid.NewGuid(), "5")) };
        wrong.Headers.Add(HeaderNames.Csrf, "forged");
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.Http.SendAsync(wrong)).StatusCode);
        Assert.Empty(await host.AllSubmissionsAsync());

        var plainLogin = await host.NewBrowser().PostAsJsonAsync("/api/auth/login", new OperatorLoginRequest(op.RoomCode, op.Number, op.Pin));
        Assert.Equal(HttpStatusCode.Forbidden, plainLogin.StatusCode);
    }

    [Fact]
    public async Task Session_cookie_is_httponly_secure_samesite_strict_and_host_prefixed()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var res = await host.NewBrowser().PostWithClientHeaderAsync("/api/auth/login", new OperatorLoginRequest(op.RoomCode, op.Number, op.Pin));
        var cookies = res.Headers.GetValues("Set-Cookie").ToList();
        var session = cookies.Single(c => c.StartsWith("__Host-qt_op="));
        Assert.Contains("httponly", session, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", session, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", session, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", session, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", session, StringComparison.OrdinalIgnoreCase);
        // the token is not in the JSON body (nothing for script to put in localStorage)
        var body = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain(session.Split(';')[0].Split('=')[1], body);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        Assert.Contains("frame-ancestors 'none'", res.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task Operators_cannot_use_admin_endpoints_and_supervisors_cannot_manage_pins()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var phone = await host.LoginAsync(op);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.Http.GetAsync("/api/admin/queue")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.NewBrowser().GetAsync("/api/admin/operators")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.NewBrowser().GetAsync("/api/session")).StatusCode);

        var supervisor = await host.AdminAsync(AdminRoles.Supervisor);
        Assert.Equal(HttpStatusCode.OK, (await supervisor.Http.GetAsync("/api/admin/queue")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await supervisor.PostAsync($"/api/admin/operators/{op.Id}/pin", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await supervisor.Http.GetAsync("/api/admin/operators")).StatusCode);
    }

    [Fact]
    public async Task Another_operator_signing_in_on_the_same_browser_ends_the_previous_session()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(2, rooms: 1);
        var shared = host.NewBrowser();
        await host.LoginAsync(ops[0], shared);
        var second = await host.LoginAsync(ops[1], shared);
        Assert.Equal(ops[1].Id, second.Session.OperatorId);
        await host.LoginAsync(ops[0]); // operator 1 is not stuck "logged in" on the shared phone
    }

    [Fact]
    public async Task Logout_ends_the_session_and_frees_the_operator()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var phone = await host.LoginAsync(op);
        Assert.Equal(HttpStatusCode.NoContent, (await phone.LogoutAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetSessionAsync()).StatusCode);
        await host.LoginAsync(op);
        var s = await host.QueryAsync(db => db.OperatorSessions.Where(x => x.OperatorId == op.Id).OrderBy(x => x.CreatedAtUtc).FirstAsync());
        Assert.Equal(SessionState.LoggedOut, s.State);
        Assert.NotNull(s.EndedAtUtc);
    }
}
