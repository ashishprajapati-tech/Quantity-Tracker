using Microsoft.EntityFrameworkCore;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;

namespace QuantityTracker.Infrastructure.Repositories;

public sealed class SubmissionRepository(IDbContextFactory<AppDbContext> factory, DbWriteQueue queue, IClock clock) : ISubmissionRepository
{
    public Task<CreateSubmissionResult> CreateAsync(NewSubmission n, CancellationToken ct = default) =>
        queue.EnqueueAsync(async (db, c) =>
        {
            // Duplicate check, sequence assignment and insert are one write transaction (BEGIN IMMEDIATE): see FcfsSequenceAllocator.
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var existing = await db.Submissions.AsNoTracking().FirstOrDefaultAsync(s => s.SubmissionGuid == n.SubmissionGuid, c);
            if (existing is not null) return new CreateSubmissionResult(existing, true);

            var device = await db.Devices.Include(d => d.AssignedOperator).FirstOrDefaultAsync(d => d.Id == n.DeviceId, c)
                         ?? throw new SubmissionRejectedException("Device is not registered");
            if (device.IsRetired) throw new SubmissionRejectedException($"{device.LogicalDeviceId} has been removed");
            var op = device.AssignedOperator ?? throw new SubmissionRejectedException($"No operator is assigned to {device.LogicalDeviceId}");
            if (!op.IsActive) throw new SubmissionRejectedException($"Operator {op.Name} is inactive");
            // Entries are only recorded while a trade is running (checked inside the write transaction, so a trade ended
            // a moment earlier is always seen).
            var tradeId = await db.Trades.Where(t => t.Status == TradeStatus.Running).Select(t => (int?)t.Id).FirstOrDefaultAsync(c)
                          ?? throw new SubmissionRejectedException(NoTradeRunningMessage);

            var sequence = await FcfsSequenceAllocator.ReserveAsync(db, 1, c);
            var s = new Submission
            {
                SubmissionGuid = n.SubmissionGuid,
                OperatorId = op.Id,
                OperatorNameSnapshot = op.Name,
                OperatorCodeSnapshot = op.EmployeeCode,
                DeviceId = device.Id,
                LogicalDeviceIdSnapshot = device.LogicalDeviceId,
                LocationSnapshot = string.IsNullOrWhiteSpace(device.Location) ? op.Location : device.Location,
                HubPortSnapshot = device.HubPortLabel,
                UsbLocationSnapshot = device.UsbLocationPath,
                Quantity = n.Quantity,
                SubmittedAtUtc = n.SubmittedAtUtc,
                Status = SubmissionStatus.Pending,
                CreatedAtUtc = clock.UtcNow,
                Source = n.Source,
                FcfsSequence = sequence,
                SourceType = SubmissionSourceType.Desktop,
                TradeId = tradeId,
            };
            db.Submissions.Add(s);
            device.LastSeenAt = n.SubmittedAtUtc;
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
            return new CreateSubmissionResult(s, false);
        }, ct);

    public const string NoTradeRunningMessage = "No trade is running – entry discarded";

    /// <summary>Accepts one entry. False when it is not Pending any more (double-click safe).</summary>
    public async Task<bool> MarkDoneAsync(long id, string user, DateTime processedAtUtc, CancellationToken ct = default) =>
        (await ProcessAsync([id], SubmissionStatus.Done, user, processedAtUtc, ct)).Count == 1;

    public Task<IReadOnlyList<Submission>> ProcessAsync(IReadOnlyCollection<long> ids, SubmissionStatus status, string user, DateTime processedAtUtc, CancellationToken ct = default)
    {
        if (ids.Count > SubmissionProcessing.MaxIdsPerCall) throw new DomainValidationException($"At most {SubmissionProcessing.MaxIdsPerCall:N0} entries can be selected at once.");
        var list = ids.Distinct().ToList();
        return queue.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var rows = await SubmissionProcessing.ApplyAsync(db, db.Submissions.Where(s => list.Contains(s.Id)), status, user, "desktop:" + user, processedAtUtc, c);
            await tx.CommitAsync(c);
            return rows;
        }, ct);
    }

    public Task<IReadOnlyList<Submission>> ProcessTradeAsync(int? tradeId, long upToSequence, SubmissionStatus status, string user, DateTime processedAtUtc, CancellationToken ct = default) =>
        queue.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var rows = await SubmissionProcessing.ApplyAsync(db, SubmissionProcessing.OfTrade(db, tradeId, upToSequence), status, user, "desktop:" + user, processedAtUtc, c);
            await tx.CommitAsync(c);
            return rows;
        }, ct);

    public async Task<IReadOnlyList<Submission>> QueryAsync(SubmissionQuery q, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var query = Apply(db.Submissions.AsNoTracking(), q);
        if (q.BeforeId is { } before) query = query.Where(s => s.Id < before);
        return await query.OrderByDescending(s => s.Id).Take(q.Take).ToListAsync(ct);
    }

    internal static IQueryable<Submission> Apply(IQueryable<Submission> query, SubmissionQuery q)
    {
        if (q.Status is { } st) query = query.Where(s => s.Status == st);
        if (q.TradeId is { } trade) query = query.Where(s => s.TradeId == trade);
        else if (q.WithoutTrade) query = query.Where(s => s.TradeId == null);
        if (q.FromUtc is { } from) query = query.Where(s => s.SubmittedAtUtc >= from);
        if (q.ToUtcExclusive is { } to) query = query.Where(s => s.SubmittedAtUtc < to);
        if (q.OperatorId is { } op) query = query.Where(s => s.OperatorId == op);
        if (q.DeviceId is { } dev) query = query.Where(s => s.DeviceId == dev);
        if (!string.IsNullOrWhiteSpace(q.Location)) query = query.Where(s => s.LocationSnapshot == q.Location);
        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            var term = q.Search.Trim();
            var pattern = "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            if (long.TryParse(term, out var number))
                query = query.Where(s => s.Id == number || s.Quantity == number
                                         || EF.Functions.Like(s.OperatorNameSnapshot, pattern, "\\")
                                         || EF.Functions.Like(s.LogicalDeviceIdSnapshot, pattern, "\\"));
            else
                query = query.Where(s => EF.Functions.Like(s.OperatorNameSnapshot, pattern, "\\")
                                         || EF.Functions.Like(s.LogicalDeviceIdSnapshot, pattern, "\\")
                                         || (s.LocationSnapshot != null && EF.Functions.Like(s.LocationSnapshot, pattern, "\\"))
                                         || (s.OperatorCodeSnapshot != null && EF.Functions.Like(s.OperatorCodeSnapshot, pattern, "\\")));
        }
        return query;
    }

    public async Task<SubmissionTotals> GetTotalsAsync(DateTime? fromUtc, DateTime? toUtcExclusive, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var pending = db.Submissions.Where(s => s.Status == SubmissionStatus.Pending);
        var pendingCount = await pending.CountAsync(ct);
        var pendingQty = await pending.SumAsync(s => (long?)s.Quantity, ct) ?? 0;

        var range = db.Submissions.AsQueryable();
        if (fromUtc is { } f) range = range.Where(s => s.SubmittedAtUtc >= f);
        if (toUtcExclusive is { } t) range = range.Where(s => s.SubmittedAtUtc < t);
        var groups = await range.GroupBy(s => s.Status)
            .Select(g => new { Status = g.Key, Count = g.Count(), Qty = g.Sum(x => (long)x.Quantity) })
            .ToListAsync(ct);

        var done = groups.FirstOrDefault(g => g.Status == SubmissionStatus.Done);
        return new SubmissionTotals(
            pendingCount, pendingQty,
            groups.Sum(g => g.Count), groups.Sum(g => g.Qty),
            done?.Count ?? 0, done?.Qty ?? 0);
    }

    public async Task<IReadOnlyList<DeviceStat>> GetDeviceStatsAsync(DateTime? fromUtc, DateTime? toUtcExclusive, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var range = db.Submissions.Where(s => s.DeviceId != null);
        if (fromUtc is { } f) range = range.Where(s => s.SubmittedAtUtc >= f);
        if (toUtcExclusive is { } t) range = range.Where(s => s.SubmittedAtUtc < t);
        var rows = await range.GroupBy(s => s.DeviceId!.Value)
            .Select(g => new { Id = g.Key, Count = g.Count(), Qty = g.Sum(x => (long)x.Quantity) })
            .ToListAsync(ct);
        return rows.Select(r => new DeviceStat(r.Id, r.Count, r.Qty)).ToList();
    }
}
