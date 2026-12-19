using System.Collections.Concurrent;

namespace QuantityTracker.Server.Services;

public sealed record LatencySummary(string Name, long Count, double P50Ms, double P95Ms, double P99Ms, double MaxMs);

/// <summary>
/// In-process latency recorder (rolling window of the most recent samples per metric) for the performance report and the
/// admin metrics endpoint. Measured on the server, so it excludes network time; the load-test tool measures end to end.
/// </summary>
public sealed class LatencyMetrics
{
    public const string QueueWait = "submission.queue_wait";
    public const string Transaction = "submission.db_transaction";
    public const string Batch = "submission.batch_size";
    public const string ServerAck = "submission.server_total";
    public const string Login = "auth.operator_login";

    private const int Window = 20_000;
    private readonly ConcurrentDictionary<string, Series> _series = new();

    public void Record(string name, double value) => _series.GetOrAdd(name, _ => new Series()).Add(value);

    public IReadOnlyList<LatencySummary> Snapshot() =>
        _series.OrderBy(kv => kv.Key).Select(kv => kv.Value.Summarize(kv.Key)).ToList();

    public void Reset() => _series.Clear();

    private sealed class Series
    {
        private readonly double[] _buffer = new double[Window];
        private long _count;
        private readonly Lock _lock = new();

        public void Add(double v)
        {
            lock (_lock)
            {
                _buffer[_count % Window] = v;
                _count++;
            }
        }

        public LatencySummary Summarize(string name)
        {
            double[] copy;
            long count;
            lock (_lock)
            {
                count = _count;
                copy = _buffer.Take((int)Math.Min(_count, Window)).ToArray();
            }
            if (copy.Length == 0) return new LatencySummary(name, 0, 0, 0, 0, 0);
            Array.Sort(copy);
            return new LatencySummary(name, count, Percentile(copy, 0.50), Percentile(copy, 0.95), Percentile(copy, 0.99), copy[^1]);
        }

        private static double Percentile(double[] sorted, double p)
        {
            var rank = (int)Math.Ceiling(p * sorted.Length) - 1;
            return Math.Round(sorted[Math.Clamp(rank, 0, sorted.Length - 1)], 3);
        }
    }
}
