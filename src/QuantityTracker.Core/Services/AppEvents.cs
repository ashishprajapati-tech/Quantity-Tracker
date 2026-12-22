using QuantityTracker.Core.Input;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Core.Services;

public enum NoticeSeverity
{
    Info,
    Success,
    Warning,
    Error,
}

public sealed record InputNotice(DateTime TimestampUtc, NoticeSeverity Severity, string Message, int? DeviceId = null);

public sealed record RawKeyObservation(RawKeyEvent Event, string? PhysicalKey, string? DeviceLabel, string Outcome);

/// <summary>
/// In-process event hub. Events are raised on background threads; UI subscribers must marshal to the dispatcher.
/// A failing subscriber never breaks the input pipeline.
/// </summary>
public sealed class AppEvents
{
    public event Action<Submission>? SubmissionCreated;
    /// <summary>Entries accepted (Done) or rejected, in one batch.</summary>
    public event Action<IReadOnlyCollection<long>, SubmissionStatus>? SubmissionsProcessed;
    public event Action<BufferSnapshot>? BufferChanged;
    public event Action<InputNotice>? Notice;
    public event Action? DevicesChanged;
    public event Action<RawKeyObservation>? RawKey;
    /// <summary>Operators, devices or settings changed: "operators", "devices", "settings".</summary>
    public event Action<string>? DataChanged;

    public void PublishSubmissionCreated(Submission s) => Safe(SubmissionCreated, h => h(s));
    public void PublishSubmissionsProcessed(IReadOnlyCollection<long> ids, SubmissionStatus status)
    {
        if (ids.Count > 0) Safe(SubmissionsProcessed, h => h(ids, status));
    }
    public void PublishBuffer(BufferSnapshot b) => Safe(BufferChanged, h => h(b));
    public void PublishNotice(NoticeSeverity sev, string message, int? deviceId = null) =>
        Safe(Notice, h => h(new InputNotice(DateTime.UtcNow, sev, message, deviceId)));
    public void PublishDevicesChanged() => Safe(DevicesChanged, h => h());
    public void PublishRawKey(RawKeyObservation o) => Safe(RawKey, h => h(o));
    public void PublishDataChanged(string what) => Safe(DataChanged, h => h(what));

    private static void Safe<T>(T? handlers, Action<T> invoke) where T : Delegate
    {
        if (handlers is null) return;
        foreach (var d in handlers.GetInvocationList())
        {
            try { invoke((T)d); }
            catch { /* subscriber failure must not affect capture */ }
        }
    }
}
