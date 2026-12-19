namespace QuantityTracker.Server.Hosting;

/// <summary>Bound from the "QuantityTracker" configuration section (appsettings.json, environment, command line).</summary>
public sealed class ServerOptions
{
    public const string Section = "QuantityTracker";

    /// <summary>Data root. Default: %ProgramData%\QuantityTracker\Server. Holds Data\, Logs\, Backups\, Exports\.</summary>
    public string? DataDirectory { get; set; }

    /// <summary>Simulation mode: separate database, seeded demo rooms/operators/admin with published credentials, banner on every page.</summary>
    public bool Simulation { get; set; }

    /// <summary>
    /// Remote networks allowed to reach the server (CIDR). Anything else gets 403 before authentication runs.
    /// Default: loopback and the RFC 1918 / link-local private ranges. Narrow this to the shop-floor subnet in production.
    /// </summary>
    public string[] AllowedNetworks { get; set; } = ["127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "fe80::/10"];

    /// <summary>Login attempts allowed per client IP per minute (operators and administrators separately).</summary>
    public int LoginAttemptsPerMinutePerIp { get; set; } = 30;

    /// <summary>Maximum submissions committed in one database transaction (group commit).</summary>
    public int MaxBatchSize { get; set; } = 64;

    /// <summary>Admitted-but-uncommitted submissions above this are refused with 503 (retryable) instead of queuing without bound.</summary>
    public int MaxQueueDepth { get; set; } = 5000;

    /// <summary>Automatic online backup interval (0 = off).</summary>
    public double BackupIntervalHours { get; set; } = 24;
    /// <summary>Automatic backups kept (older ones are deleted).</summary>
    public int BackupRetentionCount { get; set; } = 30;
    public string? BackupDirectory { get; set; }

    /// <summary>How often stale/expired sessions are swept.</summary>
    public int SessionSweepSeconds { get; set; } = 60;

    /// <summary>PBKDF2 iterations for PINs and admin passwords (tests lower it).</summary>
    public int HashIterations { get; set; } = 100_000;
}
