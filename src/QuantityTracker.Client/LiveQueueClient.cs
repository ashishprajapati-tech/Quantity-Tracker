using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using QuantityTracker.Contracts;

namespace QuantityTracker.Client;

public enum LiveConnectionState { Disconnected, Connecting, Connected, Reconnecting }

/// <summary>
/// Real-time view of the server's FCFS pending queue for a dashboard.
/// <list type="number">
/// <item>Subscribe to the hub first, buffering notifications.</item>
/// <item>Load the authoritative snapshot (counter read before rows, so nothing between the two can be missed).</item>
/// <item>Apply the buffered notifications through <see cref="QueueReconciler"/> (duplicates and stale ones are ignored).</item>
/// <item>A gap in sequence numbers → fetch "changes after LastSequence". A reconnect → reload the snapshot (Done actions
/// on already-seen items while offline are only visible that way).</item>
/// </list>
/// All state changes happen under one lock; <see cref="Changed"/> is raised outside it with an immutable copy of the view.
/// </summary>
public sealed class LiveQueueClient : IAsyncDisposable
{
    private readonly AdminApiClient _api;
    private readonly QueueReconciler _queue = new();
    private readonly object _gate = new();
    private readonly HubConnection _hub;
    private List<Action>? _buffer;
    private CancellationTokenSource? _gapRepair;
    private int _resyncRunning;

    public LiveConnectionState State { get; private set; } = LiveConnectionState.Disconnected;
    public long LastSequence { get { lock (_gate) return _queue.LastSequence; } }
    public int ActiveOperators { get; private set; } = -1;

    /// <summary>The pending queue changed: items in ascending FCFS sequence.</summary>
    public event Action<IReadOnlyList<QueueItemDto>>? Changed;
    public event Action<LiveConnectionState>? StateChanged;
    public event Action<int>? PresenceChanged;
    /// <summary>A trade was created, changed, started, ended or deleted (Status "Deleted").</summary>
    public event Action<TradeDto>? TradeChanged;
    public event Action<Exception>? Error;

    public LiveQueueClient(AdminApiClient api, bool longPollingOnly = false)
    {
        _api = api;
        _hub = new HubConnectionBuilder()
            .WithUrl(new Uri(api.BaseAddress, HubEvents.HubPath.TrimStart('/')), o =>
            {
                // The hub connection does not share the API client's cookie container: pass the session cookie explicitly.
                o.Headers["Cookie"] = api.CookieHeader;
                if (api.TestHandlerFactory is { } test)
                {
                    o.Transports = HttpTransportType.LongPolling;
                    o.HttpMessageHandlerFactory = _ => test();
                    return;
                }
                if (longPollingOnly) o.Transports = HttpTransportType.LongPolling;
                if (api.PinnedThumbprint is not null)
                {
                    o.HttpMessageHandlerFactory = inner =>
                    {
                        if (inner is HttpClientHandler h) h.ServerCertificateCustomValidationCallback = (_, cert, _, errors) => api.AcceptCertificate(cert, errors);
                        return inner;
                    };
                    o.WebSocketConfiguration = ws => ws.RemoteCertificateValidationCallback = (_, cert, _, errors) => api.AcceptCertificate(cert, errors);
                }
            })
            .WithAutomaticReconnect(new BackoffRetry())
            .Build();
        _hub.ServerTimeout = TimeSpan.FromSeconds(30);
        _hub.KeepAliveInterval = TimeSpan.FromSeconds(10);

        _hub.On<QueueItemDto>(HubEvents.SubmissionCommitted, item => Enqueue(() => OnCommitted(item)));
        _hub.On<SubmissionsProcessedDto>(HubEvents.SubmissionsProcessed, p => Enqueue(() => { foreach (var seq in p.Sequences) OnProcessed(seq); }));
        _hub.On<TradeDto>(HubEvents.TradeChanged, t => TradeChanged?.Invoke(t));
        _hub.On<PresenceChangedDto>(HubEvents.PresenceChanged, p =>
        {
            ActiveOperators = p.ActiveOperators;
            PresenceChanged?.Invoke(p.ActiveOperators);
        });
        _hub.Reconnecting += _ => { SetState(LiveConnectionState.Reconnecting); return Task.CompletedTask; };
        _hub.Reconnected += async _ =>
        {
            SetState(LiveConnectionState.Connected);
            await ResyncAsync();
        };
        _hub.Closed += _ => { SetState(LiveConnectionState.Disconnected); return Task.CompletedTask; };
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        SetState(LiveConnectionState.Connecting);
        lock (_gate) _buffer = [];
        await _hub.StartAsync(ct);
        SetState(LiveConnectionState.Connected);
        var snapshot = await _api.QueueAsync(ct);
        List<Action> buffered;
        lock (_gate)
        {
            _queue.LoadSnapshot(snapshot);
            buffered = _buffer!;
            _buffer = null;
            foreach (var a in buffered) a();
        }
        Publish();
    }

    public async Task StopAsync()
    {
        _gapRepair?.Cancel();
        await _hub.StopAsync();
        SetState(LiveConnectionState.Disconnected);
    }

    /// <summary>Accepts an item on the server and removes it from the view immediately (the broadcast is idempotent).</summary>
    public async Task<QueueItemDto> MarkDoneAsync(QueueItemDto item, CancellationToken ct = default)
    {
        var done = await _api.MarkDoneAsync(item.Id, ct);
        lock (_gate) _queue.ApplyProcessed(item.Sequence);
        Publish();
        return done;
    }

    /// <summary>Accepts (<paramref name="accept"/>) or rejects the given items (individual or selected).</summary>
    public async Task<ProcessResultDto> ProcessAsync(IReadOnlyList<QueueItemDto> items, bool accept, CancellationToken ct = default)
    {
        var result = await _api.ProcessAsync(new ProcessSubmissionsRequest(accept ? "accept" : "reject", items.Select(i => i.Id).ToList()), ct);
        lock (_gate) foreach (var i in items) _queue.ApplyProcessed(i.Sequence);
        Publish();
        return result;
    }

    /// <summary>
    /// Accepts or rejects every pending item of one trade (null = entries without trade) that this view holds now: the
    /// server is told the current contiguous high-water mark, so an entry committed after this call starts is never included.
    /// </summary>
    public async Task<ProcessResultDto> ProcessAllAsync(int? tradeId, bool accept, CancellationToken ct = default)
    {
        long upTo;
        List<QueueItemDto> items;
        lock (_gate)
        {
            upTo = _queue.LastSequence;
            items = _queue.Pending.Where(i => i.TradeId == tradeId && i.Sequence <= upTo).ToList();
        }
        var result = await _api.ProcessAsync(new ProcessSubmissionsRequest(accept ? "accept" : "reject", null, All: true, TradeId: tradeId, UpToSequence: upTo), ct);
        lock (_gate) foreach (var i in items) _queue.ApplyProcessed(i.Sequence);
        Publish();
        return result;
    }

    public IReadOnlyList<QueueItemDto> Pending { get { lock (_gate) return _queue.Pending.ToList(); } }

    /// <summary>Reloads the authoritative pending snapshot (after a reconnect, or on demand).</summary>
    public async Task ResyncAsync()
    {
        if (Interlocked.Exchange(ref _resyncRunning, 1) == 1) return;
        try
        {
            var snapshot = await _api.QueueAsync();
            lock (_gate) _queue.LoadSnapshot(snapshot);
            Publish();
        }
        catch (Exception ex)
        {
            Error?.Invoke(ex);
        }
        finally
        {
            Volatile.Write(ref _resyncRunning, 0);
        }
    }

    private void Enqueue(Action apply)
    {
        lock (_gate)
        {
            if (_buffer is not null) { _buffer.Add(apply); return; }
            apply();
        }
        Publish();
    }

    // called under _gate
    private void OnCommitted(QueueItemDto item)
    {
        var (outcome, _) = _queue.ApplyCommitted(item);
        if (outcome == ReconcileOutcome.GapDetected) ScheduleGapRepair();
    }

    // called under _gate
    private void OnProcessed(long sequence) => _queue.ApplyProcessed(sequence);

    private void ScheduleGapRepair()
    {
        _gapRepair?.Cancel();
        var cts = _gapRepair = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400, cts.Token); // late notifications usually close the gap by themselves
                long after;
                lock (_gate)
                {
                    if (!_queue.HasGap) return;
                    after = _queue.LastSequence;
                }
                var changes = await _api.ChangesAfterAsync(after, cts.Token);
                lock (_gate) _queue.ApplyChanges(changes);
                Publish();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Error?.Invoke(ex); }
        });
    }

    private void Publish()
    {
        IReadOnlyList<QueueItemDto> view;
        lock (_gate)
        {
            if (_buffer is not null || !_queue.IsInitialized) return;
            view = _queue.Pending.ToList();
        }
        Changed?.Invoke(view);
    }

    private void SetState(LiveConnectionState s)
    {
        State = s;
        StateChanged?.Invoke(s);
    }

    public async ValueTask DisposeAsync()
    {
        _gapRepair?.Cancel();
        await _hub.DisposeAsync();
    }

    /// <summary>Retries forever: 0.5 s, 1 s, 2 s … capped at 10 s. A dashboard must never give up on its own.</summary>
    private sealed class BackoffRetry : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext ctx) => TimeSpan.FromMilliseconds(Math.Min(500 * Math.Pow(2, Math.Min(ctx.PreviousRetryCount, 5)), 10000));
    }
}
