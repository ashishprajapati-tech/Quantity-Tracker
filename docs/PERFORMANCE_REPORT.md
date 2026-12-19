# Performance test report

## Summary

| Target | Result (two runs) | Verdict |
|---|---|---|
| Submission acknowledgement p95 < 200 ms, **normal use** (15 operators) | p95 **26–32 ms**, p99 37–52 ms | ✅ Met with a wide margin |
| Submission acknowledgement p95 < 200 ms, **50 operators pressing Enter in the same instant** | p95 **194 / 268 ms**, p99 269–278 ms | ⚠️ Borderline. See [Analysis](#analysis). |
| Dashboard propagation < 500 ms | after commit/ack: p99 **6.5–17 ms**; from the operator's Enter: p99 ≤ 279 ms, max 284 ms | ✅ Met |
| No lost or duplicate submissions | 2,031 acknowledged entries: 0 missing at the dashboard, 0 duplicates, sequences unique and contiguous | ✅ Met |

The integrity guarantees hold under load and are covered independently by the automated tests, including a
kill of the real server process mid-burst. The latency targets hold for realistic traffic. Pure 50-way simultaneity on
this laptop-class machine, which also ran the load generator, lands around the 200 ms p95 line.

## Environment

| Item | Value |
|---|---|
| Machine | Intel Core i7-10610U (4 cores / 8 threads, laptop, 1.8 GHz base), 32 GB RAM, NVMe SSD (SK hynix PC711), Windows 11 Pro |
| Software | .NET 10.0.16, server Release build, simulation mode, SQLite WAL `synchronous=FULL` |
| Topology | **Server and load generator on the same machine** over loopback HTTPS (real Kestrel, TLS, cookies, CSRF, WebSocket). The load generator competes with the server for the same 8 threads. |
| Server settings | Defaults (PBKDF2 100,000 iterations, `MaxBatchSize` 64), except the per-IP login limit, raised from 30 to 1000/min because all 50 "devices" share one IP in this test |
| Date | 2026-12-19 |

**Not measured:** Wi-Fi latency, real phones, and a dedicated server box. On a plant LAN add the Wi-Fi round trip, typically 2–20 ms and much more at the edge of coverage. That time is spent before the request reaches the server and does not affect ordering.

## Method

Tool: `tools/QuantityTracker.LoadTest` (`dotnet run --project tools/QuantityTracker.LoadTest -c Release -- --url https://<server>:5443/ [--thumbprint <sha1>]`).
It refuses to run against a non-simulation server unless `--allow-production` is given.

1. **Login.** 50 operators log in, 10 at a time, each with its own connection and cookie jar (like separate devices).
2. **Steady phase.** 15 operators each submit every 0.5–3 s (random) for 60 s, which is about 515 entries.
3. **Burst phase.** All 50 operators are released at the same instant by an asynchronous gate, 10 rounds, giving 500 entries.
4. **Dashboard.** An admin SignalR connection records when every `submissionCommitted` notification arrives.
5. **Reconnection.**
   - 20 operator devices open a **new** TLS connection and resume their session (`GET /api/session`), as after a Wi-Fi drop.
   - The dashboard disconnects and reconnects 10 times, including the snapshot reload.
6. **Integrity.** Every acknowledged request ID must arrive at the dashboard exactly once. Sequence numbers must be unique and contiguous.
7. **Server metrics.** The server's own measurements (`GET /api/admin/metrics`) are read at the end.

Client times are measured with `Stopwatch` from just before sending to response received, so they include TLS and HTTP processing. Steady-phase
think time is closed-loop: each operator waits for its acknowledgement before its next entry, as a real operator does. This hides
nothing here, because each operator has at most one outstanding request by design.

A first run (not reported) blocked 50 thread-pool threads in the **load generator** while waiting for the burst gate. It
showed an artificial plateau at about 300 ms. That was fixed in the tool (an asynchronous gate) before the runs below.

## Results

### Run 2

| Metric (client side, ms) | Samples | p50 | p95 | p99 | max |
|---|---:|---:|---:|---:|---:|
| Operator login (PBKDF2 + session) | 50 | 246.0 | 336.5 | 346.1 | 346.1 |
| Submission ack: all | 1016 | 33.7 | 183.1 | 268.5 | 270.3 |
| Submission ack: steady (15 ops) | 516 | 13.4 | 26.2 | 36.6 | 50.8 |
| Submission ack: burst (50 at once) | 500 | 111.3 | 194.0 | 269.3 | 270.3 |
| Dashboard propagation after ack | 1016 | 0.2 | 2.1 | 6.5 | 25.4 |
| Dashboard propagation from Enter | 1016 | 34.2 | 188.7 | 269.1 | 270.3 |
| Operator session resume (new TLS connection) | 20 | 26.2 | 30.7 | 31.2 | 31.2 |
| Dashboard reconnect + snapshot | 10 | 167.8 | 246.2 | 246.2 | 246.2 |

| Metric (server side, ms) | Samples | p50 | p95 | p99 | max |
|---|---:|---:|---:|---:|---:|
| auth.operator_login | 50 | 229.5 | 302.3 | 323.6 | 323.6 |
| submission.queue_wait | 1016 | 0.9 | 81.8 | 121.7 | 143.3 |
| submission.db_transaction (per batch) | 532 | 8.9 | 23.9 | 80.9 | 143.5 |
| submission.batch_size (count) | 532 | 1 | 1 | 32 | 43 |
| submission.server_total (admission → ack) | 1016 | 26.0 | 147.8 | 211.3 | 232.8 |

Integrity: 1016 acknowledged, 0 failures, 0 missing at the dashboard, 0 duplicate notifications, sequences 1015–2030 unique and contiguous, 0 notifications out of order.

### Run 3

| Metric (client side, ms) | Samples | p50 | p95 | p99 | max |
|---|---:|---:|---:|---:|---:|
| Operator login (PBKDF2 + session) | 50 | 279.1 | 418.4 | 421.5 | 421.5 |
| Submission ack: all | 1015 | 43.4 | 253.0 | 277.8 | 284.1 |
| Submission ack: steady (15 ops) | 515 | 14.5 | 32.2 | 51.8 | 109.6 |
| Submission ack: burst (50 at once) | 500 | 135.8 | 268.2 | 278.3 | 284.1 |
| Dashboard propagation after ack | 1015 | 0.3 | 4.3 | 17.1 | 46.7 |
| Dashboard propagation from Enter | 1015 | 44.3 | 268.2 | 278.5 | 284.4 |
| Operator session resume (new TLS connection) | 20 | 17.0 | 23.9 | 43.0 | 43.0 |
| Dashboard reconnect + snapshot | 10 | 121.1 | 190.5 | 190.5 | 190.5 |

| Metric (server side, ms) | Samples | p50 | p95 | p99 | max |
|---|---:|---:|---:|---:|---:|
| auth.operator_login | 50 | 235.0 | 319.7 | 345.1 | 345.1 |
| submission.queue_wait | 1015 | 0.4 | 101.5 | 121.2 | 212.7 |
| submission.db_transaction (per batch) | 525 | 9.7 | 31.2 | 88.0 | 212.8 |
| submission.batch_size (count) | 525 | 1 | 2 | 38 | 46 |
| submission.server_total (admission → ack) | 1015 | 33.9 | 212.9 | 240.3 | 250.1 |

Integrity: 1015 acknowledged, 0 failures, 0 missing, 0 duplicates, sequences 2031–3045 unique and contiguous, 0 out of order.

## Analysis

- **Normal traffic is fast.** With 15 operators each entry is committed in its own transaction (batch size 1). The commit is about 9 ms including the fsync, and the acknowledgement takes 13–15 ms end to end (p50).
- **Bursts are absorbed by group commit.** When 50 requests arrive within a few milliseconds, the first is committed alone and the next 30–45 wait for that commit (*queue wait*, p95 80–100 ms). They are then committed together in **one** transaction with one fsync (*db transaction* p99 80–90 ms for 40 rows plus audit rows). Every entry still gets its own strictly ordered number. The burst p95 of 190–270 ms is therefore about two transactions plus TLS and HTTP handling of 50 concurrent requests on 8 shared threads.
- **The co-located load generator inflates the burst figures.** It encrypts and decrypts 50 parallel TLS streams on the same CPU. On a dedicated server, and with operators whose Enter presses are naturally spread by human timing and Wi-Fi jitter, bursts are milder.
- **Dashboard propagation is negligible** (sub-millisecond p50 after commit). The end-to-end "operator presses Enter → appears on dashboard" time is essentially the acknowledgement time.
- **Login (~250 ms)** is dominated by PBKDF2 at 100,000 iterations. This is a deliberate cost per login, not per entry.

### If the burst p95 must be below 200 ms on the target hardware

Options, in order of preference:

1. **Run the server on a dedicated machine.** The figures above share 8 threads with the load generator.
2. Keep the default `synchronous=FULL`. Do **not** lower it: it is what makes an acknowledgement mean "on disk".
3. Reduce per-row work in the batch transaction (one `SaveChanges` instead of two). The gain is estimated at 10–30% of the db-transaction time and was **not** implemented, to avoid churn in the commit path.

Re-run the tool on the production server PC before go-live and attach the output to this report:

```powershell
QuantityTracker.Server.exe --simulation --data-dir D:\QtPerf --urls https://0.0.0.0:5543 --QuantityTracker:LoginAttemptsPerMinutePerIp=1000
dotnet run --project tools/QuantityTracker.LoadTest -c Release -- --url https://<server>:5543/ --out perf.md
```

Run the load generator **from another PC on the LAN** to include the real network and to avoid sharing the CPU.
