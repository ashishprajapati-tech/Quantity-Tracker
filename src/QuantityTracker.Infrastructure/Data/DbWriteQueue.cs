using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace QuantityTracker.Infrastructure.Data;

/// <summary>
/// The single serialized write pipeline for SQLite. Every write runs, in FIFO order, on one worker with its own
/// short-lived DbContext. Callers get a Task that completes only after the transaction has committed (or failed).
/// Reads use separate contexts and run concurrently thanks to WAL mode.
/// </summary>
public sealed class DbWriteQueue : IAsyncDisposable
{
    private readonly Channel<Func<Task>> _channel = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly ILogger<DbWriteQueue> _logger;
    private readonly Task _worker;

    public DbWriteQueue(IDbContextFactory<AppDbContext> factory, ILogger<DbWriteQueue> logger)
    {
        _factory = factory;
        _logger = logger;
        _worker = Task.Run(RunAsync);
    }

    public Task<T> EnqueueAsync<T>(Func<AppDbContext, CancellationToken, Task<T>> work, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = _channel.Writer.TryWrite(async () =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }
            try
            {
                await using var db = _factory.CreateDbContext();
                tcs.TrySetResult(await work(db, ct));
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        if (!accepted) tcs.TrySetException(new ObjectDisposedException(nameof(DbWriteQueue), "The database writer has shut down."));
        return tcs.Task;
    }

    public Task EnqueueAsync(Func<AppDbContext, CancellationToken, Task> work, CancellationToken ct = default) =>
        EnqueueAsync<bool>(async (db, c) =>
        {
            await work(db, c);
            return true;
        }, ct);

    /// <summary>Completes after every write queued before this call has finished.</summary>
    public Task FlushAsync() => EnqueueAsync<bool>((_, _) => Task.FromResult(true));

    private async Task RunAsync()
    {
        await foreach (var item in _channel.Reader.ReadAllAsync())
        {
            try { await item(); }
            catch (Exception ex) { _logger.LogError(ex, "Unexpected database writer failure"); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        await Task.WhenAny(_worker, Task.Delay(TimeSpan.FromSeconds(10)));
    }
}
