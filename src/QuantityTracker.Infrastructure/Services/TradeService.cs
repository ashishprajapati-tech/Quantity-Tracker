using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;

namespace QuantityTracker.Infrastructure.Services;

/// <summary>
/// Trade lifecycle. Every change runs through the serialized writer in one transaction with its AuditLog row. "One trade
/// at a time" is checked here and guaranteed by the unique index UX_Trades_OneRunning.
/// </summary>
public sealed class TradeService(
    IDbContextFactory<AppDbContext> factory,
    DbWriteQueue writer,
    ISettingsService settings,
    IClock clock,
    ILogger<TradeService> logger) : ITradeService
{
    public event Action<Trade>? Changed;

    public async Task<IReadOnlyList<TradeSummary>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var trades = await db.Trades.AsNoTracking().ToListAsync(ct);
        var groups = await db.Submissions.Where(s => s.TradeId != null)
            .GroupBy(s => new { s.TradeId, s.Status })
            .Select(g => new { g.Key.TradeId, g.Key.Status, Count = g.Count(), Qty = g.Sum(x => (long)x.Quantity) })
            .ToListAsync(ct);
        return trades
            .OrderBy(t => t.Status == TradeStatus.Running ? 0 : t.Status == TradeStatus.Draft ? 1 : 2)
            .ThenByDescending(t => t.StartedAtUtc ?? t.CreatedAtUtc)
            .ThenByDescending(t => t.Id)
            .Select(t => new TradeSummary(t, Totals(groups.Where(g => g.TradeId == t.Id).Select(g => (g.Status, g.Count, g.Qty)))))
            .ToList();
    }

    public async Task<Trade?> GetAsync(int id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Trades.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
    }

    public async Task<Trade?> GetRunningAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Trades.AsNoTracking().FirstOrDefaultAsync(t => t.Status == TradeStatus.Running, ct);
    }

    public async Task<TradeTotals> GetTotalsAsync(int? tradeId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = tradeId is int id ? db.Submissions.Where(s => s.TradeId == id) : db.Submissions.Where(s => s.TradeId == null);
        var groups = await q.GroupBy(s => s.Status).Select(g => new { Status = g.Key, Count = g.Count(), Qty = g.Sum(x => (long)x.Quantity) }).ToListAsync(ct);
        return Totals(groups.Select(g => (g.Status, g.Count, g.Qty)));
    }

    internal static TradeTotals Totals(IEnumerable<(SubmissionStatus Status, int Count, long Qty)> groups)
    {
        var list = groups.ToList();
        (int, long) Of(SubmissionStatus st) => (list.Where(g => g.Status == st).Sum(g => g.Count), list.Where(g => g.Status == st).Sum(g => g.Qty));
        var (pc, pq) = Of(SubmissionStatus.Pending);
        var (ac, aq) = Of(SubmissionStatus.Done);
        var (rc, rq) = Of(SubmissionStatus.Rejected);
        return new TradeTotals(list.Sum(g => g.Count), list.Sum(g => g.Qty), pc, pq, ac, aq, rc, rq);
    }

    public async Task<Trade> CreateAsync(TradeInput input, string user, CancellationToken ct = default)
    {
        var name = TradeFields.NormalizeName(input.Name);
        var fields = TradeFields.Validate(settings.Current.TradeFields, input.Values);
        var now = clock.UtcNow;
        var trade = await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var t = new Trade { Name = name, Status = TradeStatus.Draft, FieldsJson = TradeFields.Serialize(fields), CreatedAtUtc = now, CreatedBy = user };
            db.Trades.Add(t);
            await db.SaveChangesAsync(c);
            Audit(db, user, "TradeCreated", t, TradeFields.Summary(fields), now);
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
            return t;
        }, ct);
        return Raise(trade, "created", user);
    }

    public async Task<Trade> UpdateAsync(int id, TradeInput input, string user, CancellationToken ct = default)
    {
        var name = TradeFields.NormalizeName(input.Name);
        var fields = TradeFields.Validate(settings.Current.TradeFields, input.Values);
        var now = clock.UtcNow;
        var trade = await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var t = await Find(db, id, c);
            if (t.Status == TradeStatus.Closed) throw new DomainValidationException($"Trade {t.Label} has ended and can no longer be changed.");
            var before = $"{t.Name} | {TradeFields.Summary(t.Fields)}";
            t.Name = name;
            t.FieldsJson = TradeFields.Serialize(fields);
            Audit(db, user, "TradeUpdated", t, $"Before: {before}", now);
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
            return t;
        }, ct);
        return Raise(trade, "updated", user);
    }

    public async Task DeleteAsync(int id, string user, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var trade = await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var t = await Find(db, id, c);
            if (t.Status != TradeStatus.Draft || await db.Submissions.AnyAsync(s => s.TradeId == id, c))
                throw new DomainValidationException("Only a trade that has not been started can be deleted.");
            db.Trades.Remove(t);
            Audit(db, user, "TradeDeleted", t, null, now);
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
            return t;
        }, ct);
        Raise(trade, "deleted", user);
    }

    public async Task<Trade> StartAsync(int id, string user, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        Trade trade;
        try
        {
            trade = await writer.EnqueueAsync(async (db, c) =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(c);
                var t = await Find(db, id, c);
                if (t.Status == TradeStatus.Running) return t; // double click
                if (t.Status == TradeStatus.Closed) throw new DomainValidationException($"Trade {t.Label} has ended. Create a new trade instead.");
                var running = await db.Trades.AsNoTracking().FirstOrDefaultAsync(x => x.Status == TradeStatus.Running, c);
                if (running is not null) throw new DomainValidationException($"Trade {running.Label} is still running. End it before starting another trade.");
                t.Status = TradeStatus.Running;
                t.StartedAtUtc = now;
                t.StartedBy = user;
                Audit(db, user, "TradeStarted", t, null, now);
                await db.SaveChangesAsync(c);
                await tx.CommitAsync(c);
                return t;
            }, ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            throw new DomainValidationException("Another trade is already running. End it before starting another trade.");
        }
        return Raise(trade, "started", user);
    }

    public async Task<Trade> CloseAsync(int id, string user, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var trade = await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var t = await Find(db, id, c);
            if (t.Status == TradeStatus.Closed) return t; // double click
            if (t.Status != TradeStatus.Running) throw new DomainValidationException($"Trade {t.Label} has not been started.");
            t.Status = TradeStatus.Closed;
            t.ClosedAtUtc = now;
            t.ClosedBy = user;
            var pending = await db.Submissions.CountAsync(s => s.TradeId == id && s.Status == SubmissionStatus.Pending, c);
            Audit(db, user, "TradeEnded", t, $"{pending} entries still pending", now);
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
            return t;
        }, ct);
        return Raise(trade, "ended", user);
    }

    private static async Task<Trade> Find(AppDbContext db, int id, CancellationToken ct) =>
        await db.Trades.FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw new DomainValidationException("Trade not found.");

    private static void Audit(AppDbContext db, string user, string action, Trade t, string? details, DateTime now) =>
        db.AuditLog.Add(new AuditEntry
        {
            TimestampUtc = now, User = user, Action = action, EntityType = "Trade", EntityId = t.Id.ToString(),
            Details = $"{t.Label}{(string.IsNullOrEmpty(details) ? "" : " · " + details)}",
        });

    private Trade Raise(Trade t, string what, string user)
    {
        logger.LogInformation("Trade {Trade} {What} by {User}", t.Label, what, user);
        try { Changed?.Invoke(t); }
        catch (Exception ex) { logger.LogWarning(ex, "Trade change notification failed"); }
        return t;
    }
}
