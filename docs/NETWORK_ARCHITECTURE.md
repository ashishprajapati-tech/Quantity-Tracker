# Network multi-operator architecture

This document describes the network extension of Quantity Tracker. Operators (12–15 normally, up to 50) submit quantities
from phones, tablets and PCs through a locally hosted HTTPS website. One central server decides the first-come-first-served
(FCFS) order. Supervisors work the queue from the web admin console or from the existing desktop application.

The USB-numpad desktop mode described in [ARCHITECTURE.md](ARCHITECTURE.md) is unchanged and still works on its own.

## 1. Why this shape

| Decision | Reason |
|---|---|
| **One ASP.NET Core server process** owns all writes | The only reliable way to give a strict, gap-free FCFS order without distributed coordination. There is a single writer, and the database lock is the order. |
| **SQLite (WAL, `synchronous=FULL`)** reused from the desktop app | No database server to run, secure or expose. The data is one file, with online backup. It has been measured well beyond 50 operators (see [PERFORMANCE_REPORT.md](PERFORMANCE_REPORT.md)). The existing migrations, repositories, CSV export and backup code are reused. |
| **SignalR** for live updates | WebSockets, with automatic fallback to SSE or long polling on hostile Wi-Fi. Used only for notifications: correctness never depends on it (see §5). |
| **Vanilla HTML/JS operator page** | Loads in under 100 kB and has no build step. It works on old Android Chrome. It is easy to audit: no frameworks, and everything is rendered with `textContent`. |
| **Desktop app kept** and extended with a **Network** page | Supervisors keep the tool they know. The page is an *admin client* of the API and never writes the database directly. |
| No Redis, Kafka, message broker or microservices | Not needed at this scale; each would add a failure mode without adding a guarantee. |

```
 phones / tablets / PCs                         plant server PC (Windows service)
 ┌──────────────────────┐  HTTPS (cookie+CSRF)  ┌──────────────────────────────────────────────────────┐
 │ operator page (/)    │──────────────────────▶│ Kestrel ─ allow-list ─ security headers ─ rate limit │
 │ outbox in localStorage│◀── receipt (seq #) ──│   │                                                  │
 └──────────────────────┘                       │   ├─ Operator API ─▶ SubmissionCoordinator ──┐       │
 ┌──────────────────────┐  HTTPS + WebSocket    │   │       (admission channel, group commit)  │       │
 │ admin console /admin │◀─────────────────────▶│   ├─ Admin API                               ▼       │
 │ desktop "Network" pg │   SignalR /hubs/queue │   ├─ QueueHub ◀── QueueBroadcaster ◀── DbWriteQueue ──┼─▶ SQLite file
 └──────────────────────┘                       │   └─ health, backup, session sweeper      (one writer)│   (WAL)
                                                └──────────────────────────────────────────────────────┘
```

### Projects

| Project | Role |
|---|---|
| `QuantityTracker.Contracts` | API DTOs, error codes, hub event names, and `QueueReconciler` (the client-side ordering logic, shared by desktop and tests). No dependencies. |
| `QuantityTracker.Server` | ASP.NET Core server: endpoints, authentication, FCFS coordinator, SignalR, hosting (Windows service), operator page and admin console (`wwwroot`). |
| `QuantityTracker.Client` | .NET client: `AdminApiClient` (HTTPS API) and `LiveQueueClient` (SignalR + reconciler). Used by the desktop Network page and the load tool. |
| `QuantityTracker.Core` / `.Infrastructure` | Existing domain and data layers, extended with network entities, a migration and `FcfsSequenceAllocator`. |
| `QuantityTracker.Desktop` | Existing WPF app plus the new **Network** page. |
| `tools/QuantityTracker.LoadTest` | Latency and integrity measurement against a running server. |

## 2. FCFS rule (the definition of "first")

> **The order is the order in which the server commits submissions.** A submission's place is the `FcfsSequence` number the
> server assigns inside the same database transaction that stores it. Client clocks, client timestamps and the order in which
> dashboards happen to receive notifications are never used.

How it is enforced:

1. **Serialized admission.** `POST /api/submissions` validates the request (session, CSRF, quantity) and puts it into one in-process
   channel. Channel order is the order requests finished arriving at the server.
2. **Group commit.** A single loop takes everything waiting (up to `MaxBatchSize`, default 64) and commits it in **one**
   `BEGIN IMMEDIATE` transaction on the single database writer. Inside that transaction:
   - Request IDs already stored are answered with their original result (idempotency, §3).
   - The operator's session, operator record and room are re-checked. A session revoked after admission is refused (401) and nothing is stored.
   - `FcfsSequenceAllocator` reserves a contiguous block from the persistent `SequenceCounters` row. The new value is
     `max(counter, MAX(FcfsSequence)) + n`, so a number is never reused, even after retention deletes rows or a backup is restored.
   - Rows and audit events are inserted, and the transaction commits (`synchronous=FULL`: on disk before COMMIT returns).
3. **Acknowledge after commit only.** The HTTP response (with the sequence number) is completed only after `COMMIT` succeeded.
   If the batch fails, every item is retried on its own. An item that still fails gets `503 not_committed` (retryable). Its
   sequence block was rolled back with the transaction, so **no number is skipped and nothing is acknowledged that is not on disk**.
4. **Broadcast after acknowledge**, in commit order. A broadcast failure cannot affect stored data.

Guarantees, each covered by tests: sequence numbers are unique (unique index), gap-free over the committed rows, and
increase with `Id` and with commit time. Two operators pressing Enter "at the same time" get adjacent numbers in
server-arrival order; equal quantities are separate entries.

## 3. Idempotency (no lost, no duplicate submissions)

- Before sending, the operator page gives every entry a random `requestId` (UUID) and saves it to the device's outbox
  (`localStorage`, key `qt.outbox.v1`). The outbox holds request IDs and quantities only: **no tokens or PINs**.
- `Submissions.SubmissionGuid` has a **unique index**. Re-sending the same `requestId` always returns the original receipt
  (`duplicate: true`, same sequence number) and adds a `DuplicateRetry` audit event. The same ID reused with a different quantity or operator gets
  `409 request_id_conflict`.
- Typing the same quantity again is a *new* entry with a new ID, so legitimate repeated quantities are never merged.
- Client states shown to the operator: **Connected → Submitting → Confirmed #seq**, or **Connection lost / Awaiting
  confirmation** (the entry stays in the outbox and is re-sent automatically with exponential back-off up to 15 s),
  or **Failed** (a definitive refusal, e.g. invalid quantity; the entry is not retried and the reason is shown).
- A page reload, a crash or a Wi-Fi drop keeps the outbox. After reload the page resumes the session and re-sends.
- **Offline buffering** is off by default: while one entry is unconfirmed, the next one is refused locally with
  "this value was NOT sent". An administrator can allow up to N held entries (Settings). They are listed under
  *"Not yet accepted by the server"* and have **no queue position** until the server assigns one.

## 4. Sessions and authentication

**Operator login** needs Room ID, Operator Number and a PIN issued by an administrator.

- **PINs**: generated with a CSPRNG (4–10 digits, default 6; trivial runs and repeats are rejected). They are stored only as
  `pbkdf2-sha256$iterations$salt$hash` (100,000 iterations, 16-byte salt) and compared in constant time. A PIN is shown once to the issuing admin and never logged
  or stored in plaintext; a test scans the database, WAL and log files for it.
- **Verification outside the writer**: PBKDF2 runs on the request thread. The serialized writer then re-checks the credential
  `Version`, so a PIN reset that happens in between always wins.
- **Lockout**: after `LockoutThreshold` wrong PINs (default 5) the operator is locked for `LockoutMinutes` (default 15).
  Logins are also rate-limited per IP (30/min). Every attempt is recorded (`LoginAttempts`) and visible to admins.
  Unknown room, unknown operator and wrong PIN all return the same generic message.

**Strict single session**

- At most one `Active` session per operator. This is enforced twice:
  - The login decision runs in the single serialized writer.
  - A filtered **unique index** `UX_OperatorSessions_OneActivePerOperator (OperatorId) WHERE State='Active'` makes a second active row impossible even if the code were wrong (tested directly against the database).
- A second device gets HTTP 409 and exactly: *"Operator already logged in on another device. Contact the administrator to release the session."*
- **Same device resumes**: each browser has a long-lived random device cookie (`__Host-qt_dev`). The same browser logging in again
  *replaces* its own session; reconnecting with the existing cookie simply continues it (`GET /api/session`). Neither creates an extra session.
- **Wi-Fi drops do not release the login.** A session ends only when:
  - the operator logs out;
  - an admin forces logout, revokes the session, resets the PIN, reassigns the room, disables login or deactivates the operator or room;
  - it reaches its absolute lifetime (`SessionAbsoluteHours`, default 12);
  - no request or heartbeat arrived for `SessionStaleMinutes` (default 30; the page sends a heartbeat every 20 s).

  A stale session is ended by the background sweeper or by the next login attempt.
- Sessions are server-side rows, and cookies carry a random 256-bit token. Only its SHA-256 hash is stored. A new token is issued
  at every login (no session fixation). Logout and revocation take effect on the very next request.

**Administrators** have separate accounts (`AdminUsers`, PBKDF2 passwords of at least 10 characters, lockout) with two roles:

- **Supervisor**: queue, Accept / Reject, history, CSV export, KPIs, viewing trades and their totals.
- **Administrator**: everything, including trades (create, start, end, delete a draft, trade fields), operators, rooms, PINs, sessions, settings, admin users, audit, metrics and backups.

The server always keeps at least one active Administrator.

**Cookies and CSRF**

- Cookies: `__Host-` prefix, `HttpOnly`, `Secure`, `SameSite=Strict`, `Path=/`. Nothing secret is stored in `localStorage`.
- Every state-changing request needs the per-session synchronizer token in `X-CSRF-Token`. Login needs the
  `X-QT-Client` header, which a cross-site form cannot set.
- The operator's identity and room come **only from the server-side session**. `operatorId`/`room` fields in a request body
  are ignored (tested), so a modified frontend cannot submit as someone else.

## 5. Real-time dashboards

1. The client subscribes to `/hubs/queue` (admins only; operator cookies are refused) **before** loading the pending snapshot.
   The snapshot reads the sequence counter *first*, so anything committed in between arrives as a notification and nothing is missed.
2. Notifications go through `QueueReconciler`:
   - Items are kept sorted by **sequence**, never by arrival.
   - Duplicates are ignored.
   - A "processed" notice that overtakes its "committed" notice is remembered, so it cannot resurrect the item.
   - `LastSequence` is the contiguous high-water mark. A notification beyond `LastSequence + 1` reveals a **gap**. After 400 ms the client fetches `GET /api/admin/queue/changes?after=LastSequence`, which is authoritative.
3. After a reconnect, the client reloads the snapshot, because Accept / Reject actions taken by others while it was offline may concern items it already had.
4. Accept / Reject (`POST /api/admin/submissions/process`: one id, a selection, or `all` for one trade with `upToSequence`)
   change only Pending rows, so they are idempotent. They record the time and admin user name, keep the row (history), write
   `Processed` / `RejectedByAdmin` audit events and notify all dashboards with one `submissionsProcessed` batch event.
   Reject is refused unless Settings → Enable Reject is on.
5. Trade changes are pushed as `tradeChanged`. A commit reads the running trade inside the same transaction that allocates
   the FCFS number: with no trade running the request is refused with `409 no_trade_running` (written to
   `SubmissionAuditEvents`; the operator page drops it from its outbox and shows "Not recorded"). The operator page shows the
   running trade (`/api/session`, heartbeat, `GET /api/trade`) and disables sending while none is running.

The same logic exists in C# (`QueueReconciler`, used by the desktop) and in JavaScript (`wwwroot/admin/admin.js`). Both are tested.

## 6. Security summary

| Control | Implementation |
|---|---|
| Transport | HTTPS only (Kestrel). HSTS for non-loopback hosts. The certificate comes from a private LAN CA (`deploy/server/New-ServerCertificate.ps1`). |
| Network exposure | One TCP port (default 5443). The firewall rule allows the local subnet only, on Private/Domain profiles. An application allow-list (`AllowedNetworks`, RFC 1918 + loopback by default) refuses other source addresses. SQLite has no network port. |
| Headers | Strict CSP (`default-src 'self'`, no inline script or style), `X-Frame-Options: DENY`, `nosniff`, `Referrer-Policy: no-referrer`, `Cache-Control: no-store` on `/api`. |
| Authorization | Separate authentication schemes for operators and admins, plus role policies. Operators cannot reach admin endpoints or the hub. |
| Secrets in logs | Request logging records path and status only. PINs, cookies, tokens and passwords are never logged (verified by test and by scanning the load-test server log). |
| Least privilege | The Windows service runs as the virtual account `NT SERVICE\QuantityTrackerServer`. The data folder and config file are ACL-restricted. |
| Audit | `SubmissionAuditEvents` covers accept, duplicate retry, refusal at commit (including no running trade), admin Accept and Reject. Trade create / start / end / delete and trade-field changes are in `AuditLog`. `AuditLog` covers every admin action (PIN issue without the PIN, force logout, settings, and so on). `LoginAttempts` records every login. |

## 7. Data model additions (migration `NetworkMultiOperator`)

| Table | Purpose |
|---|---|
| `Rooms` | Room ID (code, unique, case-insensitive), name, active flag. |
| `Operators` (+`RoomId`) | The existing operator table is reused. `EmployeeCode` is the Operator Number. |
| `OperatorCredentials` | PIN hash, issued at/by, expiry, failed attempts, lock, login-disabled, revoked, `Version`. |
| `OperatorSessions` | Server-side sessions: token hash, CSRF token, device-key hash, IP, user agent, created/last seen/expires/ended, end reason, `State`. |
| `AdminUsers`, `AdminSessions` | Administrator accounts and sessions. |
| `LoginAttempts` | Every operator/admin login attempt with the reason. |
| `Submissions` (+`FcfsSequence`, `SourceType`, `RoomId`, `SessionId`) | Unique `FcfsSequence`, unique `SubmissionGuid`, index `(Status, FcfsSequence)`. |
| `SubmissionAuditEvents` | Per-submission audit trail (no foreign key, so it survives retention purges). |
| `SequenceCounters` | Persistent high-water mark for FCFS numbers. |
| `ApplicationSettings` | The existing key/value table. Network settings are stored as `Network.Settings` (JSON). |

All times are UTC (`DateTimeKind.Utc` enforced by a value converter) and shown in local time.

The migration backfills `FcfsSequence = Id` for existing rows and seeds the counter, so **existing production data is kept
and keeps its numbers** (tested with a database created at the old schema).

## 8. Reliability

| Event | Behaviour |
|---|---|
| Graceful stop or restart (service stop, upgrade) | Admission stops (new requests get retryable 503). Everything already admitted is committed and acknowledged within 20 s, then the process exits. Clients re-send with the same IDs. |
| Crash or power loss | Unacknowledged work was never confirmed to anyone. Acknowledged work is on disk (`synchronous=FULL`). On restart, SQLite WAL recovery runs and clients re-send. *Tested by killing the real server process mid-burst.* |
| Service restart policy | The SCM restarts the service after 5 s, 10 s, then 60 s. Start type is Automatic. |
| Second server instance on the same data | Refused: `server.lock` is held with `FileShare.None`. |
| Disk or database error | `503` (busy, retryable) or `500`, never acknowledged. `/health/ready` reports `database: false`. |
| Backups | An online backup through the single writer (consistent) every `BackupIntervalHours` (24), keeping `BackupRetentionCount` (30). Also on demand from the admin console. |
| Restore | `Restore-ServerDatabase.ps1` stages the backup. At start-up the server keeps the current database as `pre-restore_*.db`, swaps in the backup and **continues numbering after the highest number ever issued**. |
| Health | `GET /health/live` (process alive), `GET /health/ready` (database reachable, accepting submissions, last sequence, queue depth). |
