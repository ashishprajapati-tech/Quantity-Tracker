using Microsoft.EntityFrameworkCore;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Infrastructure.Data;

/// <summary>
/// Opening trades. Runs inside the caller's write transaction (the serialized writer plus BEGIN IMMEDIATE), so two
/// callers can never both open a trade; the unique index UX_Trades_OneOpen is the second guard.
/// </summary>
public static class TradeLifecycle
{
    /// <summary>The open trade, or a newly opened one when there is none.</summary>
    public static async Task<Trade> GetOrOpenAsync(AppDbContext db, TradeNaming naming, DateTime nowUtc, string user, CancellationToken ct)
    {
        var open = await db.Trades.FirstOrDefaultAsync(t => t.Status == TradeStatus.Open, ct);
        return open ?? await OpenNewAsync(db, naming, nowUtc, user, ct);
    }

    /// <summary>Opens the next trade, named from <paramref name="naming"/>. No other trade may be open (save the previous one first).</summary>
    public static async Task<Trade> OpenNewAsync(AppDbContext db, TradeNaming naming, DateTime nowUtc, string user, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A trade must be opened inside a write transaction.");
        var last = await db.Trades.AsNoTracking().OrderByDescending(t => t.Id).FirstOrDefaultAsync(ct);
        var local = nowUtc.ToLocalTime();
        var index = TradeNames.NextIndex(naming, last, local);
        var trade = new Trade
        {
            Name = TradeNames.Format(naming, index, local),
            Status = TradeStatus.Open,
            NameIndex = index,
            NamingKey = naming.Key,
            OpenedAtUtc = nowUtc,
        };
        db.Trades.Add(trade);
        await db.SaveChangesAsync(ct);
        db.AuditLog.Add(new AuditEntry
        {
            TimestampUtc = nowUtc, User = user, Action = "TradeOpened", EntityType = "Trade", EntityId = trade.Id.ToString(), Details = trade.Label,
        });
        await db.SaveChangesAsync(ct);
        return trade;
    }
}
