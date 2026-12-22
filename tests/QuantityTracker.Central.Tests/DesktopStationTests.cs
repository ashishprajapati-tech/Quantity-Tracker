using Microsoft.AspNetCore.Http.Connections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Services;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Central;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.StationSync;

namespace QuantityTracker.Central.Tests;

/// <summary>Stand-in for DPAPI so the test also runs off Windows. The desktop uses <see cref="DpapiSecretProtector"/>.</summary>
internal sealed class ReversingProtector : ISecretProtector
{
    public string Protect(string secret) => new(secret.Reverse().ToArray());
    public string Unprotect(string protectedSecret) => new(protectedSecret.Reverse().ToArray());
}

/// <summary>The desktop app's own sync pieces (SQLite outbox, station config, CentralSyncService) against the real server.</summary>
[Collection(PostgresCollection.Name)]
public class DesktopStationTests(PostgresFixture pg)
{
    [Fact]
    public async Task A_desktop_registers_with_a_code_and_its_sqlite_outbox_reaches_the_server()
    {
        await using var host = await CentralHost.StartAsync(pg);
        var g = host.Global();
        var region = await g.PostAsync<RegionView>("/api/regions", new RegionInput("UAE", "UAE", "Asia/Dubai"));
        var room = await g.PostAsync<RoomView>("/api/rooms", new RoomInput(region.Id, "Dubai 1"));
        var group = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("UAE floor", TradeGroupScope.Region, region.Id, null, null, null));
        await g.PutAsync<AssignResult>($"/api/rooms/{room.Id}/trade-group", new AssignRoomInput(group.Id));
        var code = await g.PostAsync<RegistrationCodeView>($"/api/rooms/{room.Id}/registration-codes", new { });

        var dir = Directory.CreateTempSubdirectory("qt-desktop-").FullName;
        try
        {
            var factory = new AppDbContextFactory(Path.Combine(dir, "qt.db"));
            await DatabaseInitializer.InitializeAsync(factory);
            await using var queue = new DbWriteQueue(factory, NullLogger<DbWriteQueue>.Instance);
            var config = new StationConfigStore(Path.Combine(dir, "station.json"), new ReversingProtector());

            // Three entries already typed and waiting in the outbox (as SubmissionRepository saves them on a station).
            var typed = DateTime.UtcNow;
            await using (var db = factory.CreateDbContext())
            {
                for (var i = 1; i <= 3; i++)
                    db.Submissions.Add(new Submission
                    {
                        SubmissionGuid = Guid.NewGuid(), OperatorNameSnapshot = "Fatima", LogicalDeviceIdSnapshot = "USB-0" + i, Quantity = i * 10,
                        SubmittedAtUtc = typed.AddMilliseconds(i), CreatedAtUtc = typed, FcfsSequence = i, Status = SubmissionStatus.Pending,
                        CentralState = CentralSyncState.Waiting,
                    });
                await db.SaveChangesAsync();
            }

            await using var sync = new CentralSyncService(config, new SqliteOutboxStore(factory, queue), new AppEvents(), new SystemClock(), NullLoggerFactory.Instance)
            {
                Http = host.CreateClient(),
                TransportFactory = (server, key) => new SignalRStationTransport(server, key, o =>
                {
                    o.Transports = HttpTransportType.WebSockets;
                    o.SkipNegotiation = true;
                    o.WebSocketFactory = async (context, ct) =>
                    {
                        var ws = host.Server.CreateWebSocketClient();
                        ws.ConfigureRequest = r => { foreach (var (k, v) in context.Options.Headers) r.Headers[k] = v; };
                        return await ws.ConnectAsync(context.Uri, ct);
                    };
                }),
            };

            var reg = await sync.RegisterAsync(host.Server.BaseAddress.ToString(), code.Code, "DXB-PC-01");
            Assert.Equal(("Dubai 1", room.Id), (reg.RoomName, reg.RoomId));
            Assert.True(config.IsStation);
            Assert.DoesNotContain(config.Key, File.ReadAllText(config.Path));

            for (var i = 0; i < 200 && sync.Status is not { Online: true, Waiting: 0 }; i++) await Task.Delay(50);
            Assert.Equal((true, 0), (sync.Status.Online, sync.Status.Waiting));

            await using (var db = factory.CreateDbContext())
            {
                var rows = await db.Submissions.OrderBy(s => s.FcfsSequence).ToListAsync();
                Assert.All(rows, r => Assert.Equal(CentralSyncState.Synced, r.CentralState));
                Assert.Equal([1L, 2L, 3L], rows.Select(r => r.CentralSequence!.Value));
            }
            var stored = await host.WithDbAsync(db => db.Entries.OrderBy(e => e.Sequence).ToListAsync());
            Assert.Equal(["USB-01", "USB-02", "USB-03"], stored.Select(e => e.NumpadId));
            Assert.All(stored, e => Assert.Equal("Fatima", e.OperatorName));

            await sync.ForgetAsync();
            Assert.False(config.IsStation);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (IOException) { /* temp folder; cleaned later */ }
        }
    }
}
