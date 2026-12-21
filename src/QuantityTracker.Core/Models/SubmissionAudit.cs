namespace QuantityTracker.Core.Models;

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
    /// <summary>Accepted when its trade was submitted (the stored status is Done).</summary>
    public const string Processed = "Processed";
    /// <summary>Rejected by an administrator (earlier versions only).</summary>
    public const string RejectedByAdmin = "RejectedByAdmin";
}
