using System.Text;
using QuantityTracker.Core.Services;

namespace QuantityTracker.Core.Input;

public enum BufferResultKind
{
    Ignored,
    Autorepeat,
    Changed,
    Submit,
    Rejected,
}

public readonly record struct BufferResult(
    BufferResultKind Kind,
    string Text = "",
    int Quantity = 0,
    Guid SubmissionGuid = default,
    string? Reason = null,
    DateTime? SubmittedAtUtc = null);

public sealed record BufferSnapshot(
    int DeviceId,
    string Text,
    bool IsSaving,
    bool HasUnsavedRetry,
    int UnsavedCount,
    DateTime? LastKeyUtc,
    string? LastMessage);

/// <summary>A validated entry whose save failed and that could not be put back on the device display. Retried with the same guid.</summary>
public sealed record UnsavedEntry(int DeviceId, Guid SubmissionGuid, string Text, int Quantity, DateTime SubmittedAtUtc);

public interface IInputBufferManager
{
    /// <summary>Processes one key event for a registered device. Thread-safe.</summary>
    BufferResult ProcessKey(int deviceId, RawKeyEvent e);

    /// <summary>
    /// Completes a save. On failure the value is never dropped: it is put back into the (empty) buffer so the
    /// operator can press Enter to retry with the same SubmissionGuid, or - if the operator is already typing the
    /// next value - kept in the device's unsaved list for automatic retry. Returns true if restored into the buffer.
    /// </summary>
    bool CompleteSubmission(int deviceId, Guid submissionGuid, bool persisted, string? message);

    /// <summary>Discards the partial (un-entered) input of a device, e.g. on disconnect. Returns the discarded text.
    /// A restored, still-unsaved value is moved to the unsaved list instead of being discarded.</summary>
    string ResetDevice(int deviceId);

    /// <summary>Moves all unsaved entries back to "saving" and returns them for a retry.</summary>
    IReadOnlyList<UnsavedEntry> BeginRetryUnsaved();

    BufferSnapshot GetSnapshot(int deviceId);
    IReadOnlyList<BufferSnapshot> GetAll();
}

/// <summary>
/// Independent numeric buffer per registered device. Every operation takes a single lock, so interleaved key events
/// from many devices (and completions arriving from the database thread) never mix digits between devices.
/// Several saves per device may be in flight at once, so a slow database never blocks or loses the next entry.
/// </summary>
public sealed class InputBufferManager(ISettingsService settings) : IInputBufferManager
{
    public const int MaxBufferLength = 20;

    /// <summary>A key that is "down" but has produced no event for this long is assumed to have lost its key-up.</summary>
    public static readonly TimeSpan StaleKeyDown = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly Dictionary<int, DeviceBuffer> _buffers = new();

    private sealed class DeviceBuffer
    {
        public readonly StringBuilder Text = new();
        public readonly Dictionary<int, DateTime> Down = new();
        public readonly Dictionary<Guid, UnsavedEntry> Saving = new();
        public readonly List<UnsavedEntry> Unsaved = [];
        public UnsavedEntry? Restored; // failed value currently shown in Text, retried on Enter with the same guid
        public DateTime? LastKeyUtc;
        public string? LastMessage;
    }

    public BufferResult ProcessKey(int deviceId, RawKeyEvent e)
    {
        lock (_gate)
        {
            var b = Get(deviceId);
            var keyId = (e.MakeCode != 0 ? e.MakeCode : 0x1000 + e.VirtualKey) | (e.IsE0 ? 0x10000 : 0);

            if (e.IsKeyUp)
            {
                b.Down.Remove(keyId);
                return new(BufferResultKind.Ignored);
            }

            // Autorepeat: a held key produces repeated make codes without a break code in between.
            // This is also what prevents a held or bouncing Enter from submitting twice.
            if (b.Down.TryGetValue(keyId, out var lastSeen) && e.TimestampUtc - lastSeen < StaleKeyDown)
            {
                b.Down[keyId] = e.TimestampUtc;
                return new(BufferResultKind.Autorepeat);
            }
            b.Down[keyId] = e.TimestampUtc;
            b.LastKeyUtc = e.TimestampUtc;

            var c = KeyClassifier.Classify(e.MakeCode, e.IsE0, e.VirtualKey);
            switch (c.Kind)
            {
                case KeyKind.Digit:
                case KeyKind.Invalid:
                    if (b.Text.Length < MaxBufferLength) b.Text.Append(c.Char);
                    AfterEdit(b);
                    return new(BufferResultKind.Changed, b.Text.ToString());

                case KeyKind.Backspace:
                    if (b.Text.Length > 0) b.Text.Length--;
                    AfterEdit(b);
                    return new(BufferResultKind.Changed, b.Text.ToString());

                case KeyKind.Clear:
                    b.Text.Clear();
                    b.Restored = null;
                    b.LastMessage = null;
                    return new(BufferResultKind.Changed, "");

                case KeyKind.Enter:
                    return Enter(b, deviceId, e.TimestampUtc);

                default:
                    return new(BufferResultKind.Ignored);
            }
        }
    }

    private BufferResult Enter(DeviceBuffer b, int deviceId, DateTime at)
    {
        var text = b.Text.ToString();
        var s = settings.Current;
        var v = QuantityValidator.Validate(text, s.MaxQuantity, s.AllowZero);
        if (!v.IsValid)
        {
            b.Text.Clear();
            b.Restored = null;
            b.LastMessage = text.Length == 0 ? b.LastMessage : $"Rejected '{text}': {v.Error}";
            return new(BufferResultKind.Rejected, text, Reason: v.Error);
        }

        // Re-use the guid of a failed save when the operator re-submits the restored value unchanged,
        // so a save that actually reached the database before failing can never be duplicated.
        var entry = b.Restored is { } r && r.Text == text
            ? r
            : new UnsavedEntry(deviceId, Guid.NewGuid(), text, v.Quantity, at);
        b.Restored = null;
        b.Saving[entry.SubmissionGuid] = entry;
        b.Text.Clear();
        b.LastMessage = null;
        return new(BufferResultKind.Submit, text, v.Quantity, entry.SubmissionGuid, null, entry.SubmittedAtUtc);
    }

    private static void AfterEdit(DeviceBuffer b)
    {
        b.LastMessage = null;
        if (b.Restored is not null && b.Text.ToString() != b.Restored.Text) b.Restored = null; // operator corrected the value
    }

    public bool CompleteSubmission(int deviceId, Guid submissionGuid, bool persisted, string? message)
    {
        lock (_gate)
        {
            var b = Get(deviceId);
            if (!b.Saving.Remove(submissionGuid, out var entry)) return false;
            b.LastMessage = message;
            if (persisted) return false;

            if (b.Text.Length == 0 && b.Restored is null)
            {
                b.Text.Append(entry.Text);
                b.Restored = entry;
                return true;
            }
            b.Unsaved.Add(entry);
            return false;
        }
    }

    public string ResetDevice(int deviceId)
    {
        lock (_gate)
        {
            var b = Get(deviceId);
            var text = b.Text.ToString();
            string discarded;
            if (b.Restored is not null && text == b.Restored.Text)
            {
                b.Unsaved.Add(b.Restored); // a completed entry is never discarded
                discarded = "";
            }
            else
            {
                discarded = text;
            }
            b.Restored = null;
            b.Text.Clear();
            b.Down.Clear();
            if (discarded.Length > 0) b.LastMessage = $"Partial input '{discarded}' discarded (device disconnected)";
            return discarded;
        }
    }

    public IReadOnlyList<UnsavedEntry> BeginRetryUnsaved()
    {
        lock (_gate)
        {
            var all = new List<UnsavedEntry>();
            foreach (var b in _buffers.Values)
            {
                foreach (var u in b.Unsaved) b.Saving[u.SubmissionGuid] = u;
                all.AddRange(b.Unsaved);
                b.Unsaved.Clear();
            }
            return all;
        }
    }

    public BufferSnapshot GetSnapshot(int deviceId)
    {
        lock (_gate) return Snap(deviceId, Get(deviceId));
    }

    public IReadOnlyList<BufferSnapshot> GetAll()
    {
        lock (_gate) return _buffers.Select(kv => Snap(kv.Key, kv.Value)).ToList();
    }

    private static BufferSnapshot Snap(int id, DeviceBuffer b) =>
        new(id, b.Text.ToString(), b.Saving.Count > 0, b.Restored is not null, b.Unsaved.Count, b.LastKeyUtc, b.LastMessage);

    private DeviceBuffer Get(int deviceId)
    {
        if (!_buffers.TryGetValue(deviceId, out var b)) _buffers[deviceId] = b = new DeviceBuffer();
        return b;
    }
}
