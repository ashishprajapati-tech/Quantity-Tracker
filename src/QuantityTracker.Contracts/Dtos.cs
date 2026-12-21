namespace QuantityTracker.Contracts;

// Wire contracts shared by the server, the desktop admin client, tests and the load-test tool.
// All timestamps are UTC; clients convert to local time for display.

/// <summary>Uniform error body. <see cref="Retryable"/> = the request was NOT committed and may be retried with the same request ID.</summary>
public sealed record ApiError(string Code, string Message, bool Retryable = false);

public static class ErrorCodes
{
    public const string InvalidCredentials = "invalid_credentials";
    public const string LockedOut = "locked_out";
    public const string LoginDisabled = "login_disabled";
    public const string PinExpired = "pin_expired";
    public const string AlreadyLoggedIn = "already_logged_in";
    public const string SessionInvalid = "session_invalid";
    public const string SessionRevoked = "session_revoked";
    public const string SessionExpired = "session_expired";
    public const string CsrfFailed = "csrf_failed";
    public const string InvalidQuantity = "invalid_quantity";
    public const string InvalidRequestId = "invalid_request_id";
    public const string RequestIdConflict = "request_id_conflict";
    public const string NotCommitted = "not_committed";
    public const string ServerBusy = "server_busy";
    public const string ShuttingDown = "shutting_down";
    public const string RateLimited = "rate_limited";
    public const string ValidationFailed = "validation_failed";
    public const string NotFound = "not_found";
    public const string Forbidden = "forbidden";
    /// <summary>No trade is running: the entry was not recorded and must not be retried.</summary>
    public const string NoTradeRunning = "no_trade_running";
    public const string NoTradeRunningMessage = "No trade is running. The entry was NOT recorded. Wait until the administrator starts the trade.";

    /// <summary>Shown verbatim to the second device (requirement text).</summary>
    public const string AlreadyLoggedInMessage = "Operator already logged in on another device. Contact the administrator to release the session.";
}

public static class HubEvents
{
    public const string HubPath = "/hubs/queue";
    public const string SubmissionCommitted = "submissionCommitted";
    /// <summary>Entries accepted or rejected (one batch per administrator action). Payload: <see cref="SubmissionsProcessedDto"/>.</summary>
    public const string SubmissionsProcessed = "submissionsProcessed";
    /// <summary>A trade was created, changed, started, ended or deleted. Payload: <see cref="TradeDto"/>.</summary>
    public const string TradeChanged = "tradeChanged";
    public const string PresenceChanged = "presenceChanged";
}

public static class HeaderNames
{
    public const string Csrf = "X-CSRF-Token";
    /// <summary>Required on login calls (forces a CORS preflight for cross-site requests, which the server never allows).</summary>
    public const string Client = "X-QT-Client";
}

// ------------------------------------------------------------------ operator (web) side

public sealed record OperatorLoginRequest(string? RoomCode, string? OperatorNumber, string? Pin);

public sealed record ClientPolicyDto(int MaxQuantity, int HeartbeatSeconds, bool AllowOfflineBuffering, int MaxOfflineBuffer);

public sealed record OperatorSessionDto(
    Guid SessionId,
    int OperatorId,
    string OperatorNumber,
    string OperatorName,
    int RoomId,
    string RoomCode,
    string RoomName,
    DateTime ExpiresAtUtc,
    string CsrfToken,
    ClientPolicyDto Policy,
    bool IsSimulation,
    DateTime ServerTimeUtc,
    OperatorTradeDto? Trade = null);

/// <summary>What an operator needs to know about the trade: entries are accepted only while one is running.</summary>
public sealed record OperatorTradeDto(bool Running, string? Name);

/// <summary>Body of POST /api/submissions. Quantity is sent as a string so that the server sees exactly what was typed.</summary>
public sealed record SubmitQuantityRequest(Guid RequestId, string? Quantity);

/// <summary>Returned only after the row is durably committed. <see cref="Duplicate"/> = this request ID had already been committed (a retry).</summary>
public sealed record SubmissionReceiptDto(Guid RequestId, long Sequence, int Quantity, DateTime CommittedAtUtc, bool Duplicate, string Status);

public sealed record OperatorSummaryDto(int TodayCount, long TodayQuantity, IReadOnlyList<SubmissionReceiptDto> Recent, DateTime ServerTimeUtc);

public sealed record HeartbeatDto(DateTime ServerTimeUtc, DateTime ExpiresAtUtc, OperatorTradeDto? Trade = null);

// ------------------------------------------------------------------ administrator side

public sealed record AdminLoginRequest(string? UserName, string? Password, string? ClientKind);

public sealed record AdminSessionDto(Guid SessionId, string UserName, string DisplayName, string Role, DateTime ExpiresAtUtc, string CsrfToken, bool IsSimulation);

public sealed record QueueItemDto(
    long Id,
    long Sequence,
    Guid RequestId,
    int? OperatorId,
    string OperatorNumber,
    string OperatorName,
    int? RoomId,
    string Room,
    int Quantity,
    DateTime CommittedAtUtc,
    string Status,
    DateTime? ProcessedAtUtc,
    string? ProcessedBy,
    string SourceType,
    int? TradeId = null);

/// <summary>Authoritative state: every item listed plus the highest sequence number committed so far.</summary>
public sealed record QueueSnapshotDto(long LastSequence, IReadOnlyList<QueueItemDto> Items, DateTime ServerTimeUtc);

/// <param name="Status">"Accepted" or "Rejected".</param>
public sealed record SubmissionsProcessedDto(IReadOnlyList<long> Ids, IReadOnlyList<long> Sequences, string Status, DateTime ProcessedAtUtc, string ProcessedBy);

/// <summary>
/// Body of POST /api/admin/submissions/process. Either <see cref="Ids"/> (individual or selected entries) or
/// <see cref="All"/> = every Pending entry of <see cref="TradeId"/> (null = entries without trade) with a sequence up to
/// <see cref="UpToSequence"/> — the last sequence the administrator's view had, so nothing that arrived later is included.
/// </summary>
/// <param name="Action">"accept" or "reject".</param>
public sealed record ProcessSubmissionsRequest(string? Action, IReadOnlyList<long>? Ids, bool All = false, int? TradeId = null, long? UpToSequence = null);

public sealed record ProcessResultDto(int Changed, string Status);

// ------------------------------------------------------------------ trades

public sealed record TradeFieldDto(string Label, string Type, bool Required, IReadOnlyList<string>? Options);
public sealed record TradeFieldValueDto(string Label, string Type, string? Value);

public sealed record TradeTotalsDto(
    int Entries, long Quantity,
    int PendingCount, long PendingQuantity,
    int AcceptedCount, long AcceptedQuantity,
    int RejectedCount, long RejectedQuantity);

/// <param name="Status">"Draft", "Running" or "Closed".</param>
public sealed record TradeDto(
    int Id,
    string Name,
    string Status,
    IReadOnlyList<TradeFieldValueDto> Fields,
    DateTime CreatedAtUtc,
    string CreatedBy,
    DateTime? StartedAtUtc,
    string? StartedBy,
    DateTime? ClosedAtUtc,
    string? ClosedBy,
    TradeTotalsDto? Totals);

/// <param name="Values">Custom field values keyed by field label.</param>
public sealed record SaveTradeRequest(string? Name, IReadOnlyDictionary<string, string?>? Values);

public sealed record TradeOperatorRowDto(
    int? OperatorId, string OperatorNumber, string OperatorName,
    int Entries, long Quantity,
    int PendingCount, long PendingQuantity,
    int AcceptedCount, long AcceptedQuantity,
    int RejectedCount, long RejectedQuantity);

public sealed record PresenceChangedDto(int ActiveOperators, int OperatorId, string Change);

public sealed record KpiDto(
    string Scope,
    int ActiveOperators,
    int RegisteredOperators,
    int PendingCount,
    long PendingQuantity,
    int SubmittedCount,
    long SubmittedQuantity,
    int ProcessedCount,
    long ProcessedQuantity,
    long LastSequence,
    DateTime ServerTimeUtc);

public sealed record PagedResult<T>(IReadOnlyList<T> Items, long? NextCursor);

public sealed record RoomDto(int Id, string Code, string Name, bool IsActive, int OperatorCount);
public sealed record SaveRoomRequest(string? Code, string? Name, bool? IsActive);

public sealed record OperatorAdminDto(
    int Id,
    string OperatorNumber,
    string Name,
    bool IsActive,
    int? RoomId,
    string? RoomCode,
    string? RoomName,
    bool HasPin,
    DateTime? PinIssuedAtUtc,
    DateTime? PinExpiresAtUtc,
    bool PinExpired,
    bool LoginDisabled,
    bool AccessRevoked,
    DateTime? LockedUntilUtc,
    int FailedAttempts,
    DateTime? LastLoginAtUtc,
    SessionAdminDto? ActiveSession);

public sealed record SaveOperatorRequest(string? OperatorNumber, string? Name, int? RoomId);
public sealed record AssignRoomRequest(int? RoomId);
public sealed record SetFlagRequest(bool Value);

/// <summary>The only place a PIN ever appears: once, in the response to the administrator who issued it.</summary>
public sealed record PinIssuedDto(int OperatorId, string OperatorNumber, string Pin, DateTime? ExpiresAtUtc, int SessionsRevoked);

public sealed record SessionAdminDto(
    Guid Id,
    int OperatorId,
    string OperatorNumber,
    string OperatorName,
    string RoomCode,
    DateTime CreatedAtUtc,
    DateTime LastSeenAtUtc,
    DateTime ExpiresAtUtc,
    DateTime? EndedAtUtc,
    string State,
    string? EndReason,
    string? EndedBy,
    string? RemoteIp,
    string? UserAgent,
    bool IsStale);

public sealed record LoginAttemptDto(long Id, DateTime AtUtc, string Kind, string? RoomCode, string? Identifier, int? OperatorId, bool Succeeded, string Reason, string? RemoteIp);

public sealed record AuditDto(long Id, DateTime AtUtc, string User, string Action, string EntityType, string? EntityId, string? Details);

public sealed record AdminUserDto(int Id, string UserName, string DisplayName, string Role, bool IsActive, DateTime? LastLoginAtUtc);
public sealed record SaveAdminUserRequest(string? UserName, string? DisplayName, string? Role, string? Password, bool? IsActive);

public sealed record ServerSettingsDto(
    int MaxQuantity,
    int SessionAbsoluteHours,
    int SessionStaleMinutes,
    int HeartbeatSeconds,
    int LockoutThreshold,
    int LockoutMinutes,
    int PinExpiryDays,
    int PinLength,
    bool AllowOfflineBuffering,
    int MaxOfflineBuffer,
    int AdminSessionHours,
    bool RejectEnabled = false);

public sealed record HealthDto(string Status, bool Database, long LastSequence, int QueueDepth, bool AcceptingSubmissions, string Version, bool IsSimulation, DateTime ServerTimeUtc);

public sealed record BackupResultDto(string Path, long Bytes);
