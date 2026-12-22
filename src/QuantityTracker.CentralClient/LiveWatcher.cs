using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using QuantityTracker.Contracts;

namespace QuantityTracker.CentralClient;

/// <summary>
/// An admin's live connection to the central server (WP08, US05): watches one trade group at a time and keeps a
/// <see cref="LiveTradeBoard"/> current from the hub's events. Reconnects on its own and reloads the board when it does,
/// and fills any missed entry from the server, so the board always adds up to what the server holds.
/// </summary>
public sealed class LiveWatcher : IAsyncDisposable
{
    private readonly HubConnection _hub;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _watchLock = new(1, 1);
    private LiveTradeBoard? _board;

    /// <param name="configure">Transport options (tests use it to reach an in-memory server).</param>
    public LiveWatcher(Uri server, Func<Task<string?>> accessToken, Action<HttpConnectionOptions>? configure = null, ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _hub = new HubConnectionBuilder()
            .WithUrl(new Uri(server, LiveHubNames.Path.TrimStart('/')), o =>
            {
                o.AccessTokenProvider = accessToken;
                configure?.Invoke(o);
            })
            .WithAutomaticReconnect(new RetryForever())
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .Build();

        _hub.On<List<LiveEntry>>(LiveHubNames.EntryEvent, list =>
        {
            if (_board is { } b && b.AddEntries(list)) CatchUpLater(b);
            Raise(_board);
        });
        _hub.On<RoomStatus>(LiveHubNames.RoomStatusEvent, s =>
        {
            _board?.ApplyRoomStatus(s);
            Raise(_board);
        });
        _hub.On<TradeChanged>(LiveHubNames.TradeEvent, t =>
        {
            _board?.ApplyTrade(t);
            Raise(_board);
            TradeSubmitted?.Invoke(t);
        });
        _hub.On<RoomsChanged>(LiveHubNames.RoomsEvent, r =>
        {
            if (_board is { } b && b.TradeGroupId == r.TradeGroupId) ReloadLater(b.TradeGroupId);
        });
        _hub.Reconnecting += _ =>
        {
            ConnectionChanged?.Invoke(false);
            return Task.CompletedTask;
        };
        _hub.Reconnected += _ =>
        {
            ConnectionChanged?.Invoke(true);
            if (_board is { } b) ReloadLater(b.TradeGroupId);
            return Task.CompletedTask;
        };
        _hub.Closed += _ =>
        {
            ConnectionChanged?.Invoke(false);
            return Task.CompletedTask;
        };
    }

    /// <summary>The board changed. Raised on a background thread.</summary>
    public event Action<BoardView>? Changed;
    /// <summary>True when connected (again), false while reconnecting or closed.</summary>
    public event Action<bool>? ConnectionChanged;
    /// <summary>A trade of the watched group was submitted (by anyone).</summary>
    public event Action<TradeChanged>? TradeSubmitted;
    /// <summary>A background reload or catch-up failed.</summary>
    public event Action<Exception>? Failed;

    public bool IsConnected => _hub.State == HubConnectionState.Connected;
    public int? WatchingTradeGroupId => _board?.TradeGroupId;
    public BoardView? Current => _board?.View();

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _hub.StartAsync(ct);
        ConnectionChanged?.Invoke(true);
    }

    /// <summary>Watches <paramref name="tradeGroupId"/> (and stops watching the previous group). Returns the loaded board.</summary>
    public async Task<BoardView> WatchAsync(int tradeGroupId, CancellationToken ct = default)
    {
        await _watchLock.WaitAsync(ct);
        try
        {
            if (_board is { } old && old.TradeGroupId != tradeGroupId)
            {
                _board = null;
                try { await _hub.InvokeAsync(LiveHubNames.Unwatch, old.TradeGroupId, ct); }
                catch (Exception e) when (e is not OperationCanceledException) { _logger.LogDebug(e, "Unwatch failed"); }
            }
            // The board exists before Watch is sent, so events that overtake the snapshot are kept and replayed onto it.
            var board = new LiveTradeBoard(tradeGroupId);
            _board = board;
            var snapshot = await _hub.InvokeAsync<LiveSnapshot>(LiveHubNames.Watch, tradeGroupId, ct);
            if (board.Load(snapshot)) await CatchUpAsync(board, ct);
            var view = board.View()!;
            Changed?.Invoke(view);
            return view;
        }
        finally
        {
            _watchLock.Release();
        }
    }

    public async Task StopWatchingAsync()
    {
        await _watchLock.WaitAsync();
        try
        {
            if (_board is { } old)
            {
                _board = null;
                if (IsConnected) await _hub.InvokeAsync(LiveHubNames.Unwatch, old.TradeGroupId);
            }
        }
        finally
        {
            _watchLock.Release();
        }
    }

    private async Task CatchUpAsync(LiveTradeBoard board, CancellationToken ct)
    {
        // GetSince returns at most a page; keep asking until there is no gap left.
        for (var i = 0; i < 100; i++)
        {
            var since = board.LastSequence;
            var entries = await _hub.InvokeAsync<List<LiveEntry>>(LiveHubNames.GetSince, board.TradeGroupId, since, ct);
            if (entries.Count == 0) return;
            board.AddEntries(entries);
            if (board.LastSequence == since) return; // no progress: nothing more to fetch
        }
    }

    private void CatchUpLater(LiveTradeBoard board) => _ = Task.Run(async () =>
    {
        try
        {
            await CatchUpAsync(board, CancellationToken.None);
            Raise(board);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Catching up missed entries failed");
            Failed?.Invoke(e);
        }
    });

    private void ReloadLater(int tradeGroupId) => _ = Task.Run(async () =>
    {
        try
        {
            if (_board?.TradeGroupId == tradeGroupId) await WatchAsync(tradeGroupId);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Reloading the live trade failed");
            Failed?.Invoke(e);
        }
    });

    private void Raise(LiveTradeBoard? b)
    {
        if (b is not null && ReferenceEquals(b, _board) && b.View() is { } view) Changed?.Invoke(view);
    }

    public async ValueTask DisposeAsync()
    {
        await _hub.DisposeAsync();
        _watchLock.Dispose();
    }

    private sealed class RetryForever : IRetryPolicy
    {
        private static readonly TimeSpan[] Delays = [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];
        public TimeSpan? NextRetryDelay(RetryContext context) =>
            context.PreviousRetryCount < Delays.Length ? Delays[context.PreviousRetryCount] : TimeSpan.FromSeconds(30);
    }
}
