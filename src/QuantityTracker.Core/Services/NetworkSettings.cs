using QuantityTracker.Core.Models;

namespace QuantityTracker.Core.Services;

/// <summary>Administrator-configurable policy for the network (web operator) mode. Stored in ApplicationSettings with a "Network." prefix.</summary>
public sealed record NetworkSettings
{
    /// <summary>Hard upper bound of a session, regardless of activity (one shift).</summary>
    public int SessionAbsoluteHours { get; init; } = 12;
    /// <summary>
    /// A session with no request/heartbeat for this long is stale and expires. Until then a Wi-Fi drop or phone sleep does
    /// NOT release the login: only the same browser can resume it (or an administrator releases it).
    /// </summary>
    public int SessionStaleMinutes { get; init; } = 30;
    public int HeartbeatSeconds { get; init; } = 20;
    /// <summary>Consecutive failed PIN attempts before the operator is locked out.</summary>
    public int LockoutThreshold { get; init; } = 5;
    public int LockoutMinutes { get; init; } = 15;
    /// <summary>Days until an issued PIN expires. 0 = never.</summary>
    public int PinExpiryDays { get; init; }
    public int PinLength { get; init; } = 6;
    /// <summary>Allow the page to hold several unconfirmed entries while the server is unreachable (shown as NOT accepted).</summary>
    public bool AllowOfflineBuffering { get; init; }
    public int MaxOfflineBuffer { get; init; } = 20;
    /// <summary>Administrator console session lifetime.</summary>
    public int AdminSessionHours { get; init; } = 10;

    public const int MinPinLength = 4;
    public const int MaxPinLength = 10;

    public void Validate()
    {
        if (SessionAbsoluteHours is < 1 or > 72) throw new DomainValidationException("Session lifetime must be 1–72 hours.");
        if (SessionStaleMinutes is < 2 or > 24 * 60) throw new DomainValidationException("Stale session timeout must be 2–1440 minutes.");
        if (HeartbeatSeconds is < 5 or > 300) throw new DomainValidationException("Heartbeat must be 5–300 seconds.");
        if (HeartbeatSeconds * 3 > SessionStaleMinutes * 60) throw new DomainValidationException("The stale timeout must be at least three heartbeats long.");
        if (LockoutThreshold is < 3 or > 20) throw new DomainValidationException("Lockout threshold must be 3–20 attempts.");
        if (LockoutMinutes is < 1 or > 24 * 60) throw new DomainValidationException("Lockout duration must be 1–1440 minutes.");
        if (PinExpiryDays is < 0 or > 3650) throw new DomainValidationException("PIN expiry must be 0 (never) to 3650 days.");
        if (PinLength is < MinPinLength or > MaxPinLength) throw new DomainValidationException($"PIN length must be {MinPinLength}–{MaxPinLength} digits.");
        if (MaxOfflineBuffer is < 1 or > 200) throw new DomainValidationException("Offline buffer must be 1–200 entries.");
        if (AdminSessionHours is < 1 or > 72) throw new DomainValidationException("Admin session lifetime must be 1–72 hours.");
    }
}
