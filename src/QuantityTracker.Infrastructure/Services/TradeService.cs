using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;

namespace QuantityTracker.Infrastructure.Services;

/// <summary>
/// One open trade at a time; Submit closes it and opens the next. Every change runs through the serialized writer in one
/// transaction with its AuditLog rows. "One open trade" is guaranteed by that writer and by the unique index UX_Trades_OneOpen.
/// </summary>
public sealed class TradeService(
    IDbContextFactory<AppDbContext> factory,
    DbWriteQueue writer,
    ISettingsService settings,
    AppEvents events,
    IClock clock,
    ILogger<TradeService> logger) : ITradeService
{
    public event Action<Trade>? Changed;

    public async Task<Trade> GetOpenAsync(CancellationToken ct = default)
    {
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            var open = await db.Trades.AsNoTracking().FirstOrDefaultAsync(t => t.Status == TradeStatus.Open, ct);
            if (open is not null) return open;
        }
        var opened = false;
        var trade = await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var existing = await db.Trades.AsNoTracking().FirstOrDefaultAsync(t => t.Status == TradeStatus.Open, c);
            if (existing is not null) return existing; // opened meanwhile (first entry, another caller)
            var t = await TradeLifecycle.OpenNewAsync(db, settings.Current.TradeNaming, clock.UtcNow, "system", c);
            await tx.CommitAsync(c);
            opened = true;
            return t;
        }, ct);
        return opened ? Raise(trade, "opened", "system") : trade;
    }

    public async Task<Trade?> GetAsync(int id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Trades.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
    }

    public async Task<Trade?> GetLastSubmittedAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Trades.AsNoTracking().Where(t => t.Status == TradeStatus.Submitted).OrderByDescending(t => t.Id).FirstOrDefaultAsync(ct);
    }

    public async Task<SubmitResult?> SubmitAsync(int tradeId, string user, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var naming = settings.Current.TradeNaming;
        SubmitResult? result;
        IReadOnlyList<Submission> accepted = [];
        try
        {
            result = await writer.EnqueueAsync(async (db, c) =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(c);
                var t = await db.Trades.FirstOrDefaultAsync(x => x.Id == tradeId, c) ?? throw new DomainValidationException("Trade not found.");
                if (t.Status != TradeStatus.Open) return null; // already submitted (double click)
                var totals = await TotalsOf(db.Submissions.Where(s => s.TradeId == tradeId), c);
                if (totals.Entries == 0) throw new DomainValidationException($"Trade {t.Label} has no entries yet, so there is nothing to submit.");

                t.Status = TradeStatus.Submitted;
                t.SubmittedAtUtc = now;
                t.SubmittedBy = user;
                accepted = await SubmissionProcessing.AcceptTradeAsync(db, t.Id, user, now, c); // also saves the status change
                db.AuditLog.Add(new AuditEntry
                {
                    TimestampUtc = now, User = user, Action = "TradeSubmitted", EntityType = "Trade", EntityId = t.Id.ToString(),
                    Details = $"{t.Label} · {totals.Entries} entries · quantity {totals.Quantity}",
                });
                await db.SaveChangesAsync(c);
                var next = await TradeLifecycle.OpenNewAsync(db, naming, now, user, c);
                await tx.CommitAsync(c);
                return new SubmitResult(t, next, totals);
            }, ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            throw new DomainValidationException("Another trade is already open. Refresh and try again.");
        }

        if (result is null) return null;
        logger.LogInformation("Trade {Trade} submitted by {User}: {Entries} entries, quantity {Qty}; opened {Next}",
            result.Submitted.Label, user, result.Totals.Entries, result.Totals.Quantity, result.Opened.Label);
        events.PublishSubmissionsProcessed(accepted.Select(s => s.Id).ToList(), SubmissionStatus.Done);
        Raise(result.Submitted, "submitted", user);
        Raise(result.Opened, "opened", user);
        return result;
    }

    public async Task<TradeTotals> GetTotalsAsync(int tradeId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await TotalsOf(db.Submissions.Where(s => s.TradeId == tradeId), ct);
    }

    private static async Task<TradeTotals> TotalsOf(IQueryable<Submission> q, CancellationToken ct)
    {
        var count = await q.CountAsync(ct);
        var qty = count == 0 ? 0 : await q.SumAsync(s => (long)s.Quantity, ct);
        return new TradeTotals(count, qty);
    }

    public async Task<IReadOnlyList<OperatorTradeTotal>> GetOperatorTotalsAsync(int tradeId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.Submissions.AsNoTracking().Where(s => s.TradeId == tradeId)
            .Select(s => new { s.Id, s.OperatorId, s.OperatorNameSnapshot, s.LogicalDeviceIdSnapshot, s.Quantity })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.OperatorId)
            .Select(g =>
            {
                var latest = g.MaxBy(x => x.Id)!;
                return new OperatorTradeTotal(g.Key, latest.OperatorNameSnapshot, latest.LogicalDeviceIdSnapshot, g.Count(), g.Sum(x => (long)x.Quantity));
            })
            .OrderByDescending(o => o.Quantity).ThenBy(o => o.Operator, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<TradeSummary>> QueryAsync(TradeQuery q, CancellationToken ct = default)
    {
        if (q.From is { } f && q.To is { } t && t < f) throw new DomainValidationException("The end date is before the start date.");
        await using var db = await factory.CreateDbContextAsync(ct);
        var trades = db.Trades.AsNoTracking();

        // Dates apply to the submit time (local). The open trade has none yet: it counts as today.
        var today = DateOnly.FromDateTime(DateTime.Now);
        var openInRange = (q.From is null || q.From <= today) && (q.To is null || q.To >= today);
        DateTime? fromUtc = q.From?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
        DateTime? toUtc = q.To?.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
        trades = trades.Where(x => x.Status == TradeStatus.Submitted
            ? (fromUtc == null || x.SubmittedAtUtc >= fromUtc) && (toUtc == null || x.SubmittedAtUtc < toUtc)
            : openInRange);
        if (!string.IsNullOrWhiteSpace(q.SubmittedBy)) trades = trades.Where(x => x.SubmittedBy == q.SubmittedBy);
        if (!string.IsNullOrWhiteSpace(q.Name))
        {
            var term = q.Name.Trim().TrimStart('#');
            var pattern = "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            trades = int.TryParse(term, out var number)
                ? trades.Where(x => x.Id == number || EF.Functions.Like(x.Name, pattern, "\\"))
                : trades.Where(x => EF.Functions.Like(x.Name, pattern, "\\"));
        }

        var entries = db.Submissions.Where(s => s.TradeId != null);
        if (q.OperatorId is { } op) entries = entries.Where(s => s.OperatorId == op);
        if (q.DeviceId is { } dev) entries = entries.Where(s => s.DeviceId == dev);
        var narrowed = q.OperatorId is not null || q.DeviceId is not null;
        if (narrowed) trades = trades.Where(x => entries.Any(s => s.TradeId == x.Id));

        var list = await trades.OrderByDescending(x => x.Id).Take(q.Take).ToListAsync(ct);
        if (list.Count == 0) return [];
        var ids = list.Select(x => x.Id).ToList();
        var totals = await entries.Where(s => ids.Contains(s.TradeId!.Value))
            .GroupBy(s => s.TradeId!.Value)
            .Select(g => new { Id = g.Key, Count = g.Count(), Qty = g.Sum(x => (long)x.Quantity) })
            .ToDictionaryAsync(x => x.Id, ct);
        return list.Select(x => new TradeSummary(x, totals.TryGetValue(x.Id, out var tt) ? new TradeTotals(tt.Count, tt.Qty) : TradeTotals.Empty)).ToList();
    }

    public async Task<IReadOnlyList<string>> GetSubmittersAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var names = await db.Trades.AsNoTracking().Where(t => t.SubmittedBy != null).Select(t => t.SubmittedBy!).Distinct().ToListAsync(ct);
        return names.Order(StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private Trade Raise(Trade t, string what, string user)
    {
        logger.LogInformation("Trade {Trade} {What} by {User}", t.Label, what, user);
        try { Changed?.Invoke(t); }
        catch (Exception ex) { logger.LogWarning(ex, "Trade change notification failed"); }
        return t;
    }
}
