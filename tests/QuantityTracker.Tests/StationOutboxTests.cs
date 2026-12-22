using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Infrastructure.Central;

namespace QuantityTracker.Tests;

/// <summary>QTC-CR-003 WP06 on the PC: the outbox is the Submissions table, filled in the same transaction (US08 AC01).</summary>
public class StationOutboxTests
{
    [Fact]
    public async Task A_pc_that_is_not_a_station_keeps_entries_local_only()
    {
        await using var h = await TestHarness.CreateAsync();
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Asha");
        h.Source.Type(sim, "5\n");
        await h.SettleAsync();
        Assert.Null(Assert.Single(await h.AllSubmissionsAsync()).CentralState);
        Assert.Equal(0, await new SqliteOutboxStore(h.Factory, h.Queue).CountWaitingAsync(default));
    }

    [Fact]
    public async Task A_station_queues_every_entry_in_typing_order_with_its_typed_time()
    {
        await using var h = await TestHarness.CreateAsync();
        h.Station.IsStation = true;
        var a = await h.AddNumpadAsync("USB-01", 1, 1, "Asha");
        var b = await h.AddNumpadAsync("USB-02", 1, 2, "Ravi");
        foreach (var (sim, text) in new[] { (a.Sim, "5\n"), (b.Sim, "7\n"), (a.Sim, "9\n") })
        {
            h.Source.Type(sim, text);
            await h.SettleAsync();
        }

        var outbox = new SqliteOutboxStore(h.Factory, h.Queue);
        var waiting = await outbox.NextWaitingAsync(10, default);
        var rows = await h.AllSubmissionsAsync();
        Assert.Equal(rows.OrderBy(r => r.FcfsSequence).Select(r => r.SubmissionGuid), waiting.Select(w => w.EntryId));
        Assert.Equal([5, 7, 9], waiting.Select(w => w.Quantity));
        Assert.Equal(["USB-01", "USB-02", "USB-01"], waiting.Select(w => w.NumpadId));
        Assert.Equal(["Asha", "Ravi", "Asha"], waiting.Select(w => w.OperatorName));
        Assert.All(waiting.Zip(rows.OrderBy(r => r.FcfsSequence)), p => Assert.Equal(p.Second.SubmittedAtUtc, p.First.TypedAtUtc));
        Assert.All(waiting, w => Assert.Equal(DateTimeKind.Utc, w.TypedAtUtc.Kind));
        Assert.Equal(3, await outbox.CountWaitingAsync(default));
        Assert.Equal(2, (await outbox.NextWaitingAsync(2, default)).Count);
    }

    [Fact]
    public async Task Server_answers_mark_entries_sent_refused_or_still_waiting()
    {
        await using var h = await TestHarness.CreateAsync();
        h.Station.IsStation = true;
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Asha");
        foreach (var q in new[] { "1\n", "2\n", "3\n", "4\n" })
        {
            h.Source.Type(sim, q);
            await h.SettleAsync();
        }
        var outbox = new SqliteOutboxStore(h.Factory, h.Queue);
        var w = await outbox.NextWaitingAsync(10, default);

        await outbox.ApplyAsync(
        [
            new EntryAck(w[0].EntryId, EntryAckStatus.Accepted, 11, 3, false, null),
            new EntryAck(w[1].EntryId, EntryAckStatus.Duplicate, 12, 3, true, null),
            new EntryAck(w[2].EntryId, EntryAckStatus.Rejected, null, null, false, "The quantity must be between 1 and 1,000,000."),
            new EntryAck(w[3].EntryId, EntryAckStatus.NoTradeGroup, null, null, false, "No group"),
        ], default);

        var rows = (await h.AllSubmissionsAsync()).OrderBy(r => r.FcfsSequence).ToList();
        Assert.Equal((CentralSyncState.Synced, 11L, false), (rows[0].CentralState!.Value, rows[0].CentralSequence!.Value, rows[0].CentralLate));
        Assert.Equal((CentralSyncState.Synced, 12L, true), (rows[1].CentralState!.Value, rows[1].CentralSequence!.Value, rows[1].CentralLate));
        Assert.Equal(CentralSyncState.Rejected, rows[2].CentralState);
        Assert.Contains("quantity", rows[2].CentralError);
        Assert.Equal(CentralSyncState.Waiting, rows[3].CentralState);
        Assert.Equal([w[3].EntryId], (await outbox.NextWaitingAsync(10, default)).Select(x => x.EntryId));
        // The local trade and its numbers are untouched: the PC keeps working as before.
        Assert.All(rows, r => Assert.Equal(SubmissionStatus.Pending, r.Status));
    }

    [Fact]
    public async Task Waiting_entries_survive_a_restart()
    {
        var h = await TestHarness.CreateAsync();
        h.Station.IsStation = true;
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Asha");
        h.Source.Type(sim, "8\n");
        await h.SettleAsync();
        await using var again = await h.RestartAsync();
        Assert.Equal(1, await new SqliteOutboxStore(again.Factory, again.Queue).CountWaitingAsync(default));
    }

    [Fact]
    public void The_station_key_is_kept_encrypted_with_dpapi_and_read_back()
    {
        var path = Path.Combine(Path.GetTempPath(), $"qt-station-{Guid.NewGuid():N}.json");
        try
        {
            var store = new StationConfigStore(path, new DpapiSecretProtector());
            Assert.False(store.IsStation);
            store.Save("https://qtc.example", 7, 3, "Colombo 1", "7.super-secret-key-material-0123456789abcdef", DateTime.UtcNow);

            var text = File.ReadAllText(path);
            Assert.DoesNotContain("super-secret", text);
            var reloaded = new StationConfigStore(path, new DpapiSecretProtector());
            Assert.True(reloaded.IsStation);
            Assert.Equal(("https://qtc.example", 7, "Colombo 1"), (reloaded.Current!.ServerUrl, reloaded.Current.StationId, reloaded.Current.RoomName));
            Assert.Equal("7.super-secret-key-material-0123456789abcdef", reloaded.Key);

            reloaded.Clear();
            Assert.False(File.Exists(path));
            Assert.False(reloaded.IsStation);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
