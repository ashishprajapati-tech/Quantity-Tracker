using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.Server.Hosting;

namespace QuantityTracker.Server.Services;

public sealed record SubmissionCommand(Guid RequestId, int Quantity, AuthenticatedOperator Operator);

public enum SubmissionResultKind
{
    /// <summary>Committed now; a new FCFS sequence was assigned.</summary>
    Accepted,
    /// <summary>This request ID was already committed earlier (a retry); the original result is returned.</summary>
    Duplicate,
    /// <summary>Definitively refused (session ended, request ID belongs to someone else ...). Not stored.</summary>
    Rejected,
    /// <summary>Not committed because of a server/database problem. Safe to retry with the same request ID.</summary>
    Failed,
}

public sealed record SubmissionResult(SubmissionResultKind Kind, int StatusCode, SubmissionReceiptDto? Receipt = null, ApiError? Error = null, QueueItemDto? Item = null);

/// <summary>
/// THE single authoritative admission/commit coordinator for First Come, First Serve ordering.
///
/// Ordering rule (the only one the system uses): a submission's FCFS position is the order in which this coordinator
/// commits it. Validated requests are admitted into one FIFO channel; one consumer takes them in admission order, assigns
/// consecutive sequence numbers and inserts them in the same SQLite write transaction (see FcfsSequenceAllocator), and
/// only after the commit succeeds are callers acknowledged and dashboards notified. Consequences:
/// <list type="bullet">
/// <item>sequence order = admission order = durable commit order;</item>
/// <item>a failed transaction assigns no number and acknowledges nothing (the client retries with the same request ID and
///   gets a new, later position — it never jumps ahead of something already committed);</item>
/// <item>requests that fail validation never enter the channel and never consume a number;</item>
/// <item>a client disconnect after admission does not cancel the commit; the retry finds the committed row.</item>
/// </list>
/// What it does NOT prove: which operator physically pressed Enter first. Network and device delays happen before admission.
/// Several queued submissions are committed in one transaction (group commit) to keep latency low under bursts; the
/// numbers inside a batch follow admission order.
/// </summary>
public sealed class SubmissionCoordinator : IHostedService
{
    private readonly Channel<Pending> _channel = Channel.CreateUnbounded<Pending>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly DbWriteQueue _writer;
    private readonly IClock _clock;
    private readonly QueueBroadcaster _broadcaster;
    private readonly LatencyMetrics _metrics;
    private readonly ServerOptions _options;
    private readonly ILogger<SubmissionCoordinator> _logger;
    private Task _loop = Task.CompletedTask;
    private int _depth;
    private volatile bool _accepting;

    public SubmissionCoordinator(DbWriteQueue writer, IClock clock, QueueBroadcaster broadcaster, LatencyMetrics metrics, IOptions<ServerOptions> options, ILogger<SubmissionCoordinator> logger)
    {
        _writer = writer;
        _clock = clock;
        _broadcaster = broadcaster;
        _metrics = metrics;
        _options = options.Value;
        _logger = logger;
    }

    public int QueueDepth => Volatile.Read(ref _depth);
    public bool IsAccepting => _accepting;

    /// <summary>Test hook: runs on the coordinator thread after a batch is committed, before acknowledgements.</summary>
    internal Func<IReadOnlyList<SubmissionResult>, Task>? AfterCommitHook { get; set; }

    private sealed record Pending(SubmissionCommand Command, TaskCompletionSource<SubmissionResult> Completion, long AdmittedAt);

    /// <summary>Admits a validated request. The task completes after the commit (or definitive refusal/failure).</summary>
    public Task<SubmissionResult> SubmitAsync(SubmissionCommand command)
    {
        if (!_accepting) return Task.FromResult(Unavailable(ErrorCodes.ShuttingDown, "The server is restarting. Your entry was not recorded yet; it will be retried."));
        if (Interlocked.Increment(ref _depth) > _options.MaxQueueDepth)
        {
            Interlocked.Decrement(ref _depth);
            return Task.FromResult(Unavailable(ErrorCodes.ServerBusy, "The server is busy. Your entry was not recorded yet; it will be retried."));
        }
        var pending = new Pending(command, new TaskCompletionSource<SubmissionResult>(TaskCreationOptions.RunContinuationsAsynchronously), Stopwatch.GetTimestamp());
        if (!_channel.Writer.TryWrite(pending))
        {
            Interlocked.Decrement(ref _depth);
            return Task.FromResult(Unavailable(ErrorCodes.ShuttingDown, "The server is restarting. Your entry was not recorded yet; it will be retried."));
        }
        return pending.Completion.Task;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _accepting = true;
        _loop = Task.Run(RunAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>Graceful shutdown: stop admitting, then commit everything already admitted.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _accepting = false;
        _channel.Writer.TryComplete();
        var done = await Task.WhenAny(_loop, Task.Delay(TimeSpan.FromSeconds(20), CancellationToken.None));
        if (done != _loop) _logger.LogError("Submission coordinator did not drain within 20 s; {Depth} admitted request(s) were not acknowledged (clients will retry)", QueueDepth);
        else _logger.LogInformation("Submission coordinator drained");
    }

    private async Task RunAsync()
    {
        var reader = _channel.Reader;
        var batch = new List<Pending>(_options.MaxBatchSize);
        while (await reader.WaitToReadAsync())
        {
            batch.Clear();
            while (batch.Count < _options.MaxBatchSize && reader.TryRead(out var p)) batch.Add(p);
            if (batch.Count == 0) continue;

            var started = Stopwatch.GetTimestamp();
            foreach (var p in batch) _metrics.Record(LatencyMetrics.QueueWait, Stopwatch.GetElapsedTime(p.AdmittedAt, started).TotalMilliseconds);
            _metrics.Record(LatencyMetrics.Batch, batch.Count);

            IReadOnlyList<SubmissionResult> results;
            try
            {
                results = await CommitAsync(batch.Select(b => b.Command).ToList());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Commit of a batch of {Count} submission(s) failed; retrying them one by one", batch.Count);
                results = batch.Count == 1 ? [NotCommitted()] : await CommitIndividuallyAsync(batch);
            }
            _metrics.Record(LatencyMetrics.Transaction, Stopwatch.GetElapsedTime(started).TotalMilliseconds);

            if (AfterCommitHook is { } hook)
            {
                try { await hook(results); }
                catch (Exception ex) { _logger.LogWarning(ex, "After-commit hook failed"); }
            }

            for (var i = 0; i < batch.Count; i++)
            {
                Interlocked.Decrement(ref _depth);
                batch[i].Completion.TrySetResult(results[i]);
                _metrics.Record(LatencyMetrics.ServerAck, Stopwatch.GetElapsedTime(batch[i].AdmittedAt).TotalMilliseconds);
            }
            // Notify after acknowledging, in commit order. Failures here cannot affect stored data.
            foreach (var r in results)
                if (r.Kind == SubmissionResultKind.Accepted && r.Item is not null) _broadcaster.Committed(r.Item);
        }
    }

    private async Task<IReadOnlyList<SubmissionResult>> CommitIndividuallyAsync(List<Pending> batch)
    {
        var results = new List<SubmissionResult>(batch.Count);
        foreach (var p in batch)
        {
            try
            {
                results.Add((await CommitAsync([p.Command]))[0]);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Submission {RequestId} (operator {Operator}, qty {Qty}) was NOT committed", p.Command.RequestId, p.Command.Operator.OperatorNumber, p.Command.Quantity);
                results.Add(NotCommitted());
            }
        }
        return results;
    }

    private Task<IReadOnlyList<SubmissionResult>> CommitAsync(IReadOnlyList<SubmissionCommand> batch) =>
        _writer.EnqueueAsync<IReadOnlyList<SubmissionResult>>(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c); // BEGIN IMMEDIATE: the database write lock
            var now = _clock.UtcNow;

            var requestIds = batch.Select(b => b.RequestId).Distinct().ToList();
            var existing = await db.Submissions.AsNoTracking().Where(s => requestIds.Contains(s.SubmissionGuid)).ToDictionaryAsync(s => s.SubmissionGuid, c);
            var sessionIds = batch.Select(b => b.Operator.SessionId).Distinct().ToList();
            var sessions = await db.OperatorSessions.Where(s => sessionIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, c);
            var operatorIds = batch.Select(b => b.Operator.OperatorId).Distinct().ToList();
            var operators = await db.Operators.AsNoTracking().Where(o => operatorIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, c);
            var roomIds = sessions.Values.Select(s => s.RoomId).Distinct().ToList();
            var rooms = await db.Rooms.AsNoTracking().Where(r => roomIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, c);
            // Entries are recorded only while a trade is running; read inside the write transaction (an End a moment
            // earlier is always seen).
            var tradeId = await db.Trades.Where(t => t.Status == TradeStatus.Running).Select(t => (int?)t.Id).FirstOrDefaultAsync(c);

            var results = new SubmissionResult?[batch.Count];
            var inserts = new List<(int Index, Submission Row)>();
            var firstInBatch = new Dictionary<Guid, int>();
            var deferredDuplicates = new List<(int Index, int Of)>();

            for (var i = 0; i < batch.Count; i++)
            {
                var cmd = batch[i];
                if (existing.TryGetValue(cmd.RequestId, out var prior))
                {
                    results[i] = MatchExisting(prior, cmd, db, now);
                    continue;
                }
                if (firstInBatch.TryGetValue(cmd.RequestId, out var first))
                {
                    deferredDuplicates.Add((i, first));
                    continue;
                }

                if (!sessions.TryGetValue(cmd.Operator.SessionId, out var session) || session.State != SessionState.Active || session.ExpiresAtUtc <= now)
                {
                    var code = session?.State == SessionState.Expired || session?.ExpiresAtUtc <= now ? ErrorCodes.SessionExpired : ErrorCodes.SessionRevoked;
                    results[i] = Refuse(db, cmd, now, 401, code, "Your session has ended. Log in again; the entry was NOT recorded and will be resent.");
                    continue;
                }
                if (!operators.TryGetValue(cmd.Operator.OperatorId, out var op) || !op.IsActive || op.RoomId != session.RoomId
                    || !rooms.TryGetValue(session.RoomId, out var room))
                {
                    results[i] = Refuse(db, cmd, now, 401, ErrorCodes.SessionRevoked, "Your access changed. Log in again; the entry was NOT recorded.");
                    continue;
                }

                if (tradeId is null)
                {
                    results[i] = Refuse(db, cmd, now, 409, ErrorCodes.NoTradeRunning, ErrorCodes.NoTradeRunningMessage);
                    continue;
                }

                session.LastSeenAtUtc = now;
                var row = new Submission
                {
                    SubmissionGuid = cmd.RequestId,
                    OperatorId = op.Id,
                    OperatorNameSnapshot = op.Name,
                    OperatorCodeSnapshot = op.EmployeeCode,
                    DeviceId = null,
                    LogicalDeviceIdSnapshot = "WEB",
                    LocationSnapshot = room.Name,
                    RoomId = room.Id,
                    SessionId = session.Id,
                    Quantity = cmd.Quantity,
                    SubmittedAtUtc = now,
                    CreatedAtUtc = now,
                    Status = SubmissionStatus.Pending,
                    Source = "Web",
                    SourceType = SubmissionSourceType.Web,
                    TradeId = tradeId,
                };
                inserts.Add((i, row));
                firstInBatch[cmd.RequestId] = i;
            }

            if (inserts.Count > 0)
            {
                var firstSequence = await FcfsSequenceAllocator.ReserveAsync(db, inserts.Count, c);
                for (var k = 0; k < inserts.Count; k++)
                {
                    inserts[k].Row.FcfsSequence = firstSequence + k;
                    db.Submissions.Add(inserts[k].Row);
                }
                await db.SaveChangesAsync(c); // assigns Ids (still uncommitted)
                foreach (var (index, row) in inserts)
                {
                    db.SubmissionAuditEvents.Add(new SubmissionAuditEvent
                    {
                        SubmissionId = row.Id, FcfsSequence = row.FcfsSequence, RequestId = row.SubmissionGuid, EventType = SubmissionAuditTypes.Accepted,
                        AtUtc = now, Actor = "operator:" + row.OperatorCodeSnapshot, Details = $"qty {row.Quantity}, room {row.LocationSnapshot}, session {row.SessionId}",
                    });
                    var item = ToItem(row);
                    results[index] = new SubmissionResult(SubmissionResultKind.Accepted, 200, Receipt(row, duplicate: false), null, item);
                }
            }

            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);

            foreach (var (index, of) in deferredDuplicates)
            {
                var original = results[of]!;
                results[index] = original.Kind == SubmissionResultKind.Accepted && original.Receipt!.Quantity == batch[index].Quantity && batch[index].Operator.OperatorId == batch[of].Operator.OperatorId
                    ? new SubmissionResult(SubmissionResultKind.Duplicate, 200, original.Receipt with { Duplicate = true })
                    : original.Kind == SubmissionResultKind.Accepted
                        ? new SubmissionResult(SubmissionResultKind.Rejected, 409, null, new ApiError(ErrorCodes.RequestIdConflict, "This request ID was already used for a different entry."))
                        : original;
            }
            return results.Select(r => r!).ToList();
        }, CancellationToken.None);

    private static SubmissionResult MatchExisting(Submission prior, SubmissionCommand cmd, AppDbContext db, DateTime now)
    {
        if (prior.OperatorId != cmd.Operator.OperatorId || prior.Quantity != cmd.Quantity)
            return new SubmissionResult(SubmissionResultKind.Rejected, 409, null, new ApiError(ErrorCodes.RequestIdConflict, "This request ID was already used for a different entry."));
        db.SubmissionAuditEvents.Add(new SubmissionAuditEvent
        {
            SubmissionId = prior.Id, FcfsSequence = prior.FcfsSequence, RequestId = prior.SubmissionGuid, EventType = SubmissionAuditTypes.DuplicateRetry,
            AtUtc = now, Actor = "operator:" + cmd.Operator.OperatorNumber, Details = "Retry of an already committed request; original result returned",
        });
        return new SubmissionResult(SubmissionResultKind.Duplicate, 200, Receipt(prior, duplicate: true));
    }

    private static SubmissionResult Refuse(AppDbContext db, SubmissionCommand cmd, DateTime now, int status, string code, string message)
    {
        db.SubmissionAuditEvents.Add(new SubmissionAuditEvent
        {
            RequestId = cmd.RequestId, EventType = SubmissionAuditTypes.RejectedAtCommit, AtUtc = now, Actor = "operator:" + cmd.Operator.OperatorNumber,
            Details = $"{code}: qty {cmd.Quantity} not recorded",
        });
        return new SubmissionResult(SubmissionResultKind.Rejected, status, null, new ApiError(code, message));
    }

    internal static SubmissionReceiptDto Receipt(Submission s, bool duplicate) =>
        new(s.SubmissionGuid, s.FcfsSequence, s.Quantity, s.CreatedAtUtc, duplicate, SubmissionStatusText.Display(s.Status));

    internal static QueueItemDto ToItem(Submission s) =>
        new(s.Id, s.FcfsSequence, s.SubmissionGuid, s.OperatorId, s.OperatorCodeSnapshot ?? "", s.OperatorNameSnapshot, s.RoomId, s.LocationSnapshot ?? "",
            s.Quantity, s.SourceType == SubmissionSourceType.Web ? s.CreatedAtUtc : s.SubmittedAtUtc, SubmissionStatusText.Display(s.Status), s.ProcessedAtUtc, s.ProcessedBy,
            s.SourceType.ToString(), s.TradeId);

    private static SubmissionResult NotCommitted() =>
        new(SubmissionResultKind.Failed, 503, null, new ApiError(ErrorCodes.NotCommitted, "The entry was NOT recorded because of a server problem. It will be retried.", Retryable: true));

    private static SubmissionResult Unavailable(string code, string message) =>
        new(SubmissionResultKind.Failed, 503, null, new ApiError(code, message, Retryable: true));
}
