using Microsoft.EntityFrameworkCore;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Infrastructure.Data;

/// <summary>
/// Allocates First Come, First Serve sequence numbers.
///
/// Rule: a number is taken from the persistent <see cref="SequenceCounter"/> row inside the SAME transaction that
/// inserts the submission(s). The caller must hold a write transaction (Microsoft.Data.Sqlite's BeginTransaction issues
/// <c>BEGIN IMMEDIATE</c>, which takes SQLite's single database-wide write lock before anything is read). Therefore:
/// <list type="bullet">
/// <item>no two transactions — even in different processes — can read the same counter value;</item>
/// <item>a rolled-back transaction also rolls back its counter update, so failed writes consume no number;</item>
/// <item>numbers increase in commit order, because commits are serialized by that lock;</item>
/// <item>the unique index on <c>Submissions.FcfsSequence</c> is a second, independent guard.</item>
/// </list>
/// </summary>
public static class FcfsSequenceAllocator
{
    /// <summary>Reserves <paramref name="count"/> consecutive numbers and returns the first. Requires an open transaction.</summary>
    public static async Task<long> ReserveAsync(AppDbContext db, int count, CancellationToken ct = default)
    {
        if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("FCFS sequence numbers must be reserved inside the inserting transaction.");

        var counter = await db.SequenceCounters.FirstOrDefaultAsync(c => c.Name == SequenceCounter.Submissions, ct);
        // Defensive: never go below what is already stored (e.g. a database restored from an older backup of the counter).
        var maxStored = await db.Submissions.MaxAsync(s => (long?)s.FcfsSequence, ct) ?? 0;
        if (counter is null)
        {
            counter = new SequenceCounter { Name = SequenceCounter.Submissions, LastValue = maxStored };
            db.SequenceCounters.Add(counter);
        }
        var last = Math.Max(counter.LastValue, maxStored);
        counter.LastValue = last + count;
        return last + 1;
    }

    /// <summary>The last number handed out (0 if none). Readers use this as the authoritative high-water mark.</summary>
    public static async Task<long> GetLastAsync(AppDbContext db, CancellationToken ct = default)
    {
        var counter = await db.SequenceCounters.AsNoTracking().Where(c => c.Name == SequenceCounter.Submissions).Select(c => (long?)c.LastValue).FirstOrDefaultAsync(ct);
        var maxStored = await db.Submissions.MaxAsync(s => (long?)s.FcfsSequence, ct) ?? 0;
        return Math.Max(counter ?? 0, maxStored);
    }
}
