using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Infrastructure.Data;

namespace QuantityTracker.Infrastructure.Central;

/// <summary>
/// One-time import (WP09): sends the entries this PC recorded before it became a station to the central server, so the
/// region's reports hold its history. Only entries that were never meant for the server are sent (CentralState empty);
/// the server skips any it already has, so a broken import is simply run again. Nothing on this PC is changed.
/// </summary>
public sealed class EarlierEntriesImporter(IDbContextFactory<AppDbContext> factory, StationConfigStore config)
{
    public const int BatchSize = 500;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Lets tests reach an in-memory server.</summary>
    internal HttpClient Http { get; set; } = new() { Timeout = TimeSpan.FromSeconds(60) };

    public async Task<int> CountAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Submissions.CountAsync(s => s.CentralState == null, ct);
    }

    public async Task<ImportResult> ImportAsync(IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        var reg = config.Current ?? throw new DomainValidationException("Register this PC as a station first.");
        var key = config.Key;
        var url = new Uri(new Uri(reg.ServerUrl), "station/import");
        var total = await CountAsync(ct);
        int done = 0, added = 0, had = 0;
        long after = long.MinValue;
        while (true)
        {
            List<ImportInput> batch;
            long last;
            await using (var db = await factory.CreateDbContextAsync(ct))
            {
                var rows = await (from s in db.Submissions.AsNoTracking()
                                  where s.CentralState == null && s.FcfsSequence > after
                                  orderby s.FcfsSequence
                                  join t in db.Trades.AsNoTracking() on s.TradeId equals t.Id into tj
                                  from t in tj.DefaultIfEmpty()
                                  select new { s, Trade = t == null ? null : t.Name }).Take(BatchSize).ToListAsync(ct);
                if (rows.Count == 0) break;
                last = rows[^1].s.FcfsSequence;
                batch = rows.Select(x => new ImportInput(x.s.SubmissionGuid, x.s.FcfsSequence, x.Trade, x.s.LogicalDeviceIdSnapshot,
                    x.s.OperatorNameSnapshot, x.s.Quantity, DateTime.SpecifyKind(x.s.SubmittedAtUtc, DateTimeKind.Utc), Status(x.s.Status))).ToList();
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(batch, options: Json) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Station", key);
            using var response = await Http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new DomainValidationException($"The central server refused the import ({(int)response.StatusCode}): {await response.Content.ReadAsStringAsync(ct)}");
            var result = (await response.Content.ReadFromJsonAsync<ImportResult>(Json, ct))!;
            added += result.Added;
            had += result.AlreadyHad;
            done += batch.Count;
            after = last;
            progress?.Report((done, total));
        }
        return new ImportResult(added, had);
    }

    private static string Status(SubmissionStatus s) => s switch
    {
        SubmissionStatus.Done => "Accepted",
        SubmissionStatus.Rejected => "Rejected",
        _ => "Pending",
    };
}
