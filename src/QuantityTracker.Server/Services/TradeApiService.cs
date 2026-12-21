using Microsoft.EntityFrameworkCore;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;

namespace QuantityTracker.Server.Services;

/// <summary>
/// Trades and Accept/Reject over the API: maps to wire DTOs and broadcasts every change to the administrator dashboards.
/// The rules themselves live in the shared <see cref="ITradeService"/> and <see cref="SubmissionProcessing"/>.
/// </summary>
public sealed class TradeApiService(
    ITradeService trades,
    IDbContextFactory<AppDbContext> factory,
    DbWriteQueue writer,
    ISettingsService settings,
    QueueBroadcaster broadcaster,
    IClock clock,
    ILogger<TradeApiService> logger)
{
    // ------------------------------------------------------------------ trades

    public async Task<IReadOnlyList<TradeDto>> ListAsync(CancellationToken ct = default) =>
        (await trades.GetAllAsync(ct)).Select(t => ToDto(t.Trade, t.Totals)).ToList();

    public async Task<TradeTotalsDto> TotalsAsync(int? tradeId, CancellationToken ct = default) => ToDto(await trades.GetTotalsAsync(tradeId, ct));

    public async Task<OperatorTradeDto> OperatorViewAsync(CancellationToken ct = default)
    {
        var running = await trades.GetRunningAsync(ct);
        return new OperatorTradeDto(running is not null, running?.Name);
    }

    public Task<TradeDto> CreateAsync(SaveTradeRequest req, string by) => Changed(trades.CreateAsync(Input(req), by));
    public Task<TradeDto> UpdateAsync(int id, SaveTradeRequest req, string by) => Changed(trades.UpdateAsync(id, Input(req), by));
    public Task<TradeDto> StartAsync(int id, string by) => Changed(trades.StartAsync(id, by));
    public Task<TradeDto> CloseAsync(int id, string by) => Changed(trades.CloseAsync(id, by));

    public async Task DeleteAsync(int id, string by)
    {
        var t = await trades.GetAsync(id) ?? throw new DomainValidationException("Trade not found.");
        await trades.DeleteAsync(id, by);
        broadcaster.Trade(ToDto(t, null) with { Status = "Deleted" });
    }

    private async Task<TradeDto> Changed(Task<Trade> change)
    {
        var t = await change;
        var dto = ToDto(t, await trades.GetTotalsAsync(t.Id));
        broadcaster.Trade(dto);
        return dto;
    }

    private static TradeInput Input(SaveTradeRequest req) =>
        new(req.Name, req.Values ?? new Dictionary<string, string?>());

    /// <summary>Per-operator breakdown of one trade (null = entries without trade).</summary>
    public async Task<IReadOnlyList<TradeOperatorRowDto>> OperatorBreakdownAsync(int? tradeId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = tradeId is int id ? db.Submissions.Where(s => s.TradeId == id) : db.Submissions.Where(s => s.TradeId == null);
        var groups = await q.GroupBy(s => new { s.OperatorId, s.Status })
            .Select(g => new { g.Key.OperatorId, g.Key.Status, Count = g.Count(), Qty = g.Sum(x => (long)x.Quantity), Number = g.Max(x => x.OperatorCodeSnapshot), Name = g.Max(x => x.OperatorNameSnapshot) })
            .ToListAsync(ct);
        return groups.GroupBy(g => g.OperatorId).Select(op =>
        {
            int C(SubmissionStatus st) => op.Where(x => x.Status == st).Sum(x => x.Count);
            long Q(SubmissionStatus st) => op.Where(x => x.Status == st).Sum(x => x.Qty);
            return new TradeOperatorRowDto(op.Key, op.Max(x => x.Number) ?? "", op.Max(x => x.Name) ?? "", op.Sum(x => x.Count), op.Sum(x => x.Qty),
                C(SubmissionStatus.Pending), Q(SubmissionStatus.Pending), C(SubmissionStatus.Done), Q(SubmissionStatus.Done), C(SubmissionStatus.Rejected), Q(SubmissionStatus.Rejected));
        }).OrderBy(r => r.OperatorNumber, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ------------------------------------------------------------------ trade field definitions

    public IReadOnlyList<TradeFieldDto> Fields() => settings.Current.TradeFields.Select(ToDto).ToList();

    public async Task<IReadOnlyList<TradeFieldDto>> SaveFieldsAsync(IReadOnlyList<TradeFieldDto>? fields, string by, CancellationToken ct = default)
    {
        var defs = TradeFields.NormalizeDefinitions((fields ?? []).Select(f => new TradeFieldDefinition(
            f.Label, Enum.TryParse<TradeFieldType>(f.Type, true, out var type) ? type : throw new DomainValidationException($"Unknown field type '{f.Type}'."),
            f.Required, f.Options)));
        await settings.SaveAsync(settings.Current with { TradeFields = defs }, ct);
        await AuditAsync(by, "TradeFieldsChanged", "Settings", null, string.Join(", ", defs.Select(d => $"{d.Label} ({d.Type}{(d.Required ? ", required" : "")})")), ct);
        return Fields();
    }

    // ------------------------------------------------------------------ accept / reject

    public async Task<ProcessResultDto> ProcessAsync(ProcessSubmissionsRequest req, string by, CancellationToken ct = default)
    {
        var status = (req.Action ?? "").Trim().ToLowerInvariant() switch
        {
            "accept" => SubmissionStatus.Done,
            "reject" => SubmissionStatus.Rejected,
            _ => throw new DomainValidationException("Action must be 'accept' or 'reject'."),
        };
        if (status == SubmissionStatus.Rejected && !settings.Current.RejectEnabled)
            throw new DomainValidationException("Reject is turned off. An administrator can enable it in Settings.");

        var now = clock.UtcNow;
        IReadOnlyList<Submission> changed;
        if (req.All)
        {
            if (req.UpToSequence is not long upTo) throw new DomainValidationException("Accept all needs the last sequence shown (upToSequence).");
            changed = await writer.EnqueueAsync(async (db, c) =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(c);
                var rows = await SubmissionProcessing.ApplyAsync(db, SubmissionProcessing.OfTrade(db, req.TradeId, upTo), status, by, "admin:" + by, now, c);
                await tx.CommitAsync(c);
                return rows;
            }, ct);
        }
        else
        {
            var ids = (req.Ids ?? []).Distinct().ToList();
            if (ids.Count == 0) throw new DomainValidationException("Select at least one entry.");
            if (ids.Count > SubmissionProcessing.MaxIdsPerCall) throw new DomainValidationException($"At most {SubmissionProcessing.MaxIdsPerCall:N0} entries can be selected at once.");
            changed = await writer.EnqueueAsync(async (db, c) =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(c);
                var rows = await SubmissionProcessing.ApplyAsync(db, db.Submissions.Where(s => ids.Contains(s.Id)), status, by, "admin:" + by, now, c);
                await tx.CommitAsync(c);
                return rows;
            }, ct);
        }

        var text = SubmissionStatusText.Display(status);
        if (changed.Count > 0)
        {
            logger.LogInformation("{Count} entr(y/ies) {Action} by {Admin}", changed.Count, text.ToLowerInvariant(), by);
            broadcaster.Processed(new SubmissionsProcessedDto(changed.Select(r => r.Id).ToList(), changed.Select(r => r.FcfsSequence).ToList(), text, now, by));
        }
        return new ProcessResultDto(changed.Count, text);
    }

    // ------------------------------------------------------------------ mapping

    public static TradeDto ToDto(Trade t, TradeTotals? totals) =>
        new(t.Id, t.Name, t.Status.ToString(), t.Fields.Select(f => new TradeFieldValueDto(f.Label, f.Type.ToString(), f.Value)).ToList(),
            t.CreatedAtUtc, t.CreatedBy, t.StartedAtUtc, t.StartedBy, t.ClosedAtUtc, t.ClosedBy, totals is null ? null : ToDto(totals));

    public static TradeTotalsDto ToDto(TradeTotals t) =>
        new(t.Entries, t.Quantity, t.PendingCount, t.PendingQuantity, t.AcceptedCount, t.AcceptedQuantity, t.RejectedCount, t.RejectedQuantity);

    private static TradeFieldDto ToDto(TradeFieldDefinition d) => new(d.Label, d.Type.ToString(), d.Required, d.Options);

    private Task AuditAsync(string by, string action, string entity, string? id, string? details, CancellationToken ct) =>
        writer.EnqueueAsync(async (db, c) =>
        {
            db.AuditLog.Add(new AuditEntry { TimestampUtc = clock.UtcNow, User = by, Action = action, EntityType = entity, EntityId = id, Details = details });
            await db.SaveChangesAsync(c);
        }, ct);
}
