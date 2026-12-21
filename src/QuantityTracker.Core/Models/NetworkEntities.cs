namespace QuantityTracker.Core.Models;

/// <summary>Where a submission entered the system.</summary>
public enum SubmissionSourceType
{
    /// <summary>USB numpad on the Windows desktop station (Raw Input pipeline).</summary>
    Desktop = 0,
    /// <summary>Operator web page (phone, tablet, PC browser) through the central server.</summary>
    Web = 1,
}

public enum SessionState
{
    Active = 0,
    /// <summary>Ended by the operator (explicit logout).</summary>
    LoggedOut = 1,
    /// <summary>Ended by an administrator (force logout, PIN reset, access revoked, room reassignment, deactivation).</summary>
    Revoked = 2,
    /// <summary>Absolute lifetime reached, or no heartbeat within the stale window.</summary>
    Expired = 3,
    /// <summary>The same device signed in again (new session id issued; fixation protection).</summary>
    Replaced = 4,
}

/// <summary>A production room. Operators log in with the room <see cref="Code"/>.</summary>
public class Room
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>An operator's admin-issued PIN. One row per operator. The PIN itself is never stored.</summary>
public class OperatorCredential
{
    public int OperatorId { get; set; }
    /// <summary>Salted PBKDF2 hash (format: <c>pbkdf2-sha256$iterations$salt$hash</c>). Null after access was revoked.</summary>
    public string? PinHash { get; set; }
    public DateTime IssuedAtUtc { get; set; }
    public string IssuedBy { get; set; } = "";
    public DateTime? ExpiresAtUtc { get; set; }
    public int FailedAttempts { get; set; }
    public DateTime? LockedUntilUtc { get; set; }
    /// <summary>Temporarily disabled by an administrator. The PIN is kept.</summary>
    public bool LoginDisabled { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public DateTime? LastLoginAtUtc { get; set; }
    /// <summary>Changes on every issue/reset/revoke; a login that verified an older PIN version is refused.</summary>
    public int Version { get; set; }
}

/// <summary>A server-side operator session. At most one row per operator is <see cref="SessionState.Active"/> (unique filtered index).</summary>
public class OperatorSession
{
    /// <summary>Public session identifier (shown to administrators). Not the cookie secret.</summary>
    public Guid Id { get; set; }
    public int OperatorId { get; set; }
    public int RoomId { get; set; }
    /// <summary>SHA-256 of the cookie token. The token itself is never stored.</summary>
    public string TokenHash { get; set; } = "";
    /// <summary>Per-session anti-forgery token, sent by the page in the X-CSRF-Token header.</summary>
    public string CsrfToken { get; set; } = "";
    /// <summary>SHA-256 of the long-lived device cookie, used to let the same browser resume after its session cookie is lost.</summary>
    public string? DeviceKeyHash { get; set; }
    public string? UserAgent { get; set; }
    public string? RemoteIp { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime LastSeenAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    /// <summary>When the session stopped being active (logout, revoke, expiry, replacement). Null while active.</summary>
    public DateTime? EndedAtUtc { get; set; }
    public string? EndReason { get; set; }
    public string? EndedBy { get; set; }
    public SessionState State { get; set; }
}

public static class AdminRoles
{
    /// <summary>Everything, including operators, PINs, rooms, settings and other administrators.</summary>
    public const string Administrator = "Administrator";
    /// <summary>Queue, Done, history and export only.</summary>
    public const string Supervisor = "Supervisor";
}

public class AdminUser
{
    public int Id { get; set; }
    public string UserName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string Role { get; set; } = AdminRoles.Administrator;
    public bool IsActive { get; set; } = true;
    public int FailedAttempts { get; set; }
    public DateTime? LockedUntilUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? LastLoginAtUtc { get; set; }
}

public class AdminSession
{
    public Guid Id { get; set; }
    public int AdminUserId { get; set; }
    public string TokenHash { get; set; } = "";
    public string CsrfToken { get; set; } = "";
    /// <summary>"Web" or "Desktop".</summary>
    public string ClientKind { get; set; } = "Web";
    public string? RemoteIp { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime LastSeenAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? EndedAtUtc { get; set; }
    public SessionState State { get; set; }
}

/// <summary>Every operator and administrator login attempt, successful or not. Never contains the PIN/password.</summary>
public class LoginAttempt
{
    public long Id { get; set; }
    public DateTime AtUtc { get; set; }
    /// <summary>"Operator" or "Admin".</summary>
    public string Kind { get; set; } = "Operator";
    public string? RoomCode { get; set; }
    /// <summary>Operator number or admin user name as typed (truncated).</summary>
    public string? Identifier { get; set; }
    public int? OperatorId { get; set; }
    public int? AdminUserId { get; set; }
    public bool Succeeded { get; set; }
    public string Reason { get; set; } = "";
    public string? RemoteIp { get; set; }
    public string? UserAgent { get; set; }
}

/// <summary>Lifecycle of a submission (accepted, duplicate retry, rejected at commit, processed).</summary>
public class SubmissionAuditEvent
{
    public long Id { get; set; }
    public long? SubmissionId { get; set; }
    public long? FcfsSequence { get; set; }
    public Guid RequestId { get; set; }
    public string EventType { get; set; } = "";
    public DateTime AtUtc { get; set; }
    public string Actor { get; set; } = "";
    public string? Details { get; set; }
}

/// <summary>Persistent high-water marks. The FCFS sequence is taken from here (never from MAX of live rows), so a
/// number is never reused even after retention purges the newest rows.</summary>
public class SequenceCounter
{
    public string Name { get; set; } = "";
    public long LastValue { get; set; }

    public const string Submissions = "Submissions";
}

public static class SubmissionAuditTypes
{
    public const string Accepted = "Accepted";
    public const string DuplicateRetry = "DuplicateRetry";
    public const string RejectedAtCommit = "RejectedAtCommit";
    /// <summary>Accepted by an administrator (the stored status is Done).</summary>
    public const string Processed = "Processed";
    /// <summary>Rejected by an administrator.</summary>
    public const string RejectedByAdmin = "RejectedByAdmin";
}
