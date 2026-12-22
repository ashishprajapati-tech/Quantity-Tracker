using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using QuantityTracker.Contracts;

namespace QuantityTracker.StationSync;

/// <summary>The station's local outbox: every entry is saved here first, then sent (US08 AC01).</summary>
public interface IOutboxStore
{
    /// <summary>Waiting entries, oldest first (typing order).</summary>
    Task<IReadOnlyList<EntryInput>> NextWaitingAsync(int max, CancellationToken ct);
    /// <summary>Records the server's answers: Accepted and Duplicate are done, Rejected is final, NoTradeGroup stays waiting.</summary>
    Task ApplyAsync(IReadOnlyList<EntryAck> acks, CancellationToken ct);
    Task<int> CountWaitingAsync(CancellationToken ct);
}

public sealed record SyncStatus(bool Online, int Waiting, string? RoomName, double? ClockSkewMs, string? Problem)
{
    public static readonly SyncStatus Starting = new(false, 0, null, null, null);
    /// <summary>The station's clock differs from the server's by more than this: an alert is shown.</summary>
    public const double MaxSkewMs = 2000;
    public bool ClockAlert => ClockSkewMs is { } s && Math.Abs(s) > MaxSkewMs;
}

public sealed record SyncOptions
{
    public int BatchSize { get; init; } = 200;
    /// <summary>How often to look for entries when nothing woke the loop.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Wait after the server said the room is in no trade group.</summary>
    public TimeSpan NoGroupRetry { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Waits between reconnect attempts; the last one repeats.</summary>
    public IReadOnlyList<TimeSpan> Backoff { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];
}

/// <summary>
/// Sends the outbox to the central server (WP06, US08). Entries go oldest first; each is resent until the server answers,
/// and the server ignores an entry ID it already has, so a lost answer never counts an entry twice. While the server
/// cannot be reached the station keeps recording and shows Offline with its waiting count.
/// </summary>
public sealed class SyncEngine(IOutboxStore outbox, Func<IStationTransport> transportFactory, TimeProvider clock, SyncOptions? options = null,
    ILogger<SyncEngine>? logger = null) : IAsyncDisposable
{
    private readonly SyncOptions _options = options ?? new SyncOptions();
    private readonly ILogger _logger = logger ?? NullLogger<SyncEngine>.Instance;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private IStationTransport? _transport;
    private int _reportedWaiting = -1;

    public SyncStatus Status { get; private set; } = SyncStatus.Starting;
    public event Action<SyncStatus>? StatusChanged;
    /// <summary>The server refused an entry for good (it will not be sent again).</summary>
    public event Action<EntryAck>? EntryRejected;

    /// <summary>A new entry was saved: send it now instead of at the next poll.</summary>
    public void Nudge()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { /* already awake */ }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                await EnsureConnectedAsync(ct);
                failures = 0;
                wait = await SendWaitingAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Central server not reachable; entries stay in the outbox");
                await DropTransportAsync();
                Publish(Status with { Online = false, Waiting = await SafeCountAsync(ct), Problem = e.Message });
                wait = _options.Backoff[Math.Min(failures++, _options.Backoff.Count - 1)];
            }

            try { await _wake.WaitAsync(wait, ct); }
            catch (OperationCanceledException) { break; }
        }
        await DropTransportAsync();
    }

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        if (_transport is { IsConnected: true }) return;
        await DropTransportAsync();
        var transport = transportFactory();
        transport.Disconnected += OnDisconnected;
        _transport = transport;
        await transport.ConnectAsync(ct);

        var waiting = await outbox.CountWaitingAsync(ct);
        var welcome = await transport.HelloAsync(new StationHello(clock.GetUtcNow().UtcDateTime, waiting), ct);
        _reportedWaiting = waiting;
        if (Math.Abs(welcome.ClockSkewMs) > SyncStatus.MaxSkewMs)
            _logger.LogWarning("Station clock is {Skew:N0} ms off the server's", welcome.ClockSkewMs);
        Publish(new SyncStatus(true, waiting, welcome.RoomName, welcome.ClockSkewMs, null));
    }

    /// <summary>Sends batches until the outbox is empty. Returns how long to wait before looking again.</summary>
    private async Task<TimeSpan> SendWaitingAsync(CancellationToken ct)
    {
        var wait = _options.Poll;
        while (true)
        {
            var batch = await outbox.NextWaitingAsync(_options.BatchSize, ct);
            if (batch.Count == 0) break;

            var acks = await _transport!.SendAsync(batch, ct);
            await outbox.ApplyAsync(acks, ct);
            foreach (var rejected in acks.Where(a => a.Status == EntryAckStatus.Rejected))
            {
                _logger.LogWarning("Entry {Id} refused by the server: {Reason}", rejected.EntryId, rejected.Reason);
                EntryRejected?.Invoke(rejected);
            }
            if (acks.Any(a => a.Status == EntryAckStatus.NoTradeGroup))
            {
                Publish(Status with { Problem = "This room is not in a trade group yet. Entries are kept and sent once it is." });
                wait = _options.NoGroupRetry;
                break;
            }
            Publish(Status with { Problem = null });
        }

        var waiting = await outbox.CountWaitingAsync(ct);
        if (waiting != _reportedWaiting)
        {
            await _transport!.ReportPendingAsync(waiting, ct);
            _reportedWaiting = waiting;
        }
        Publish(Status with { Online = true, Waiting = waiting });
        return wait;
    }

    private void OnDisconnected()
    {
        Publish(Status with { Online = false });
        Nudge();
    }

    private async Task<int> SafeCountAsync(CancellationToken ct)
    {
        try { return await outbox.CountWaitingAsync(ct); }
        catch { return Status.Waiting; }
    }

    private async Task DropTransportAsync()
    {
        if (_transport is null) return;
        _transport.Disconnected -= OnDisconnected;
        try { await _transport.DisposeAsync(); }
        catch (Exception e) { _logger.LogDebug(e, "Closing the old connection failed"); }
        _transport = null;
    }

    private void Publish(SyncStatus status)
    {
        if (status == Status) return;
        Status = status;
        try { StatusChanged?.Invoke(status); }
        catch (Exception e) { _logger.LogWarning(e, "Sync status subscriber failed"); }
    }

    public async ValueTask DisposeAsync()
    {
        await DropTransportAsync();
        _wake.Dispose();
    }
}
