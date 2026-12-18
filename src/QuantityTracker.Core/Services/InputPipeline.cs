using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using QuantityTracker.Core.Devices;
using QuantityTracker.Core.Input;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Core.Services;

public sealed record CapturedKey(RawKeyEvent Event, RouteResult Route);

/// <summary>
/// Single-consumer pipeline: key events and device changes from the input source are queued in arrival order and
/// processed on one worker, so per-device ordering is preserved and the Raw Input thread never blocks on business logic
/// or the database. Saves run concurrently; each device's buffer stays locked for re-submission until its save completes.
/// </summary>
public sealed class InputPipeline : IAsyncDisposable
{
    private abstract record Item;
    private sealed record KeyItem(RawKeyEvent Event) : Item;
    private sealed record ChangeItem(DeviceChange Change) : Item;
    private sealed record ReconcileItem : Item;

    private readonly Channel<Item> _channel = Channel.CreateUnbounded<Item>(new UnboundedChannelOptions { SingleReader = true });
    private readonly IKeyboardInputSource _source;
    private readonly IDeviceMappingService _mapping;
    private readonly IInputBufferManager _buffers;
    private readonly ISubmissionService _submissions;
    private readonly AppEvents _events;
    private readonly ILogger<InputPipeline> _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, DateTime> _noticeThrottle = new();

    private Func<CapturedKey, bool>? _capture;
    private Task? _worker;
    private Task? _reconciler;
    private int _pending;
    private int _saving;

    public InputPipeline(IKeyboardInputSource source, IDeviceMappingService mapping, IInputBufferManager buffers,
        ISubmissionService submissions, AppEvents events, ILogger<InputPipeline> logger)
    {
        _source = source;
        _mapping = mapping;
        _buffers = buffers;
        _submissions = submissions;
        _events = events;
        _logger = logger;
    }

    public bool IsRunning => _worker is { IsCompleted: false };
    public IKeyboardInputSource Source => _source;

    public async Task StartAsync(TimeSpan? reconcileInterval = null)
    {
        _mapping.DeviceStatusChanged += OnDeviceStatusChanged;
        _source.KeyReceived += OnKey;
        _source.DeviceChanged += OnDeviceChange;
        await _mapping.InitializeAsync();
        _worker = Task.Run(() => RunAsync(_cts.Token));
        _source.Start();

        if (reconcileInterval is { } interval)
        {
            _reconciler = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(interval);
                try
                {
                    while (await timer.WaitForNextTickAsync(_cts.Token))
                    {
                        Enqueue(new ReconcileItem());
                        RetryUnsaved();
                    }
                }
                catch (OperationCanceledException) { }
            });
        }
        _logger.LogInformation("Input pipeline started using {Source}", _source.Description);
    }

    /// <summary>
    /// Routes every key event to <paramref name="handler"/> before normal processing. Return true to consume the event
    /// (no quantity entry). Used for "identify device" and "test numpad". Dispose the result to stop capturing.
    /// </summary>
    public IDisposable BeginCapture(Func<CapturedKey, bool> handler)
    {
        Volatile.Write(ref _capture, handler);
        return new CaptureScope(this, handler);
    }

    private sealed class CaptureScope(InputPipeline owner, Func<CapturedKey, bool> handler) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref owner._capture, null, handler);
    }

    /// <summary>Requests an immediate re-scan of connected devices.</summary>
    public void RequestReconcile() => Enqueue(new ReconcileItem());

    /// <summary>Waits until all queued events are processed and all saves have completed (tests, shutdown).</summary>
    public async Task DrainAsync(TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (Volatile.Read(ref _pending) > 0 || Volatile.Read(ref _saving) > 0)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Input pipeline did not drain in time.");
            await Task.Delay(5);
        }
    }

    private void OnKey(RawKeyEvent e) => Enqueue(new KeyItem(e));
    private void OnDeviceChange(DeviceChange c) => Enqueue(new ChangeItem(c));

    private void Enqueue(Item item)
    {
        Interlocked.Increment(ref _pending);
        if (!_channel.Writer.TryWrite(item)) Interlocked.Decrement(ref _pending);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var item in _channel.Reader.ReadAllAsync(ct))
            {
                try
                {
                    switch (item)
                    {
                        case KeyItem k: HandleKey(k.Event); break;
                        case ChangeItem { Change.Kind: DeviceChangeKind.Arrived } c: _mapping.OnDeviceArrived(c.Change.DeviceHandle); break;
                        case ChangeItem c: _mapping.OnDeviceRemoved(c.Change.DeviceHandle); break;
                        case ReconcileItem: _mapping.Reconcile(); break;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Input pipeline failed to process {Item}", item);
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void HandleKey(RawKeyEvent e)
    {
        var route = _mapping.Route(e.DeviceHandle);
        _events.PublishRawKey(new RawKeyObservation(e, route.Identity?.PhysicalKey, route.LogicalDeviceId, route.OutcomeText));

        var capture = Volatile.Read(ref _capture);
        if (capture is not null)
        {
            try
            {
                if (capture(new CapturedKey(e, route))) return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Key capture handler failed");
            }
        }

        if (route.DeviceId is not int deviceId)
        {
            if (!e.IsKeyUp && route.Decision is { Outcome: MatchOutcome.NeedsConfirmation or MatchOutcome.Conflict } d)
                ThrottledNotice(d.Device.PhysicalKey, $"Key press ignored from an unconfirmed device ({d.Reason}). Confirm it in Device Configuration.");
            return;
        }

        var label = route.LogicalDeviceId ?? deviceId.ToString();
        var r = _buffers.ProcessKey(deviceId, e);
        switch (r.Kind)
        {
            case BufferResultKind.Changed:
                _events.PublishBuffer(_buffers.GetSnapshot(deviceId));
                break;

            case BufferResultKind.Rejected:
                _events.PublishBuffer(_buffers.GetSnapshot(deviceId));
                if (r.Text.Length > 0)
                {
                    _events.PublishNotice(NoticeSeverity.Warning, $"{label}: entry '{r.Text}' rejected – {r.Reason}", deviceId);
                    Track(_submissions.RecordRejectionAsync(deviceId, r.Text, r.Reason ?? ""));
                }
                break;

            case BufferResultKind.Submit:
                _events.PublishBuffer(_buffers.GetSnapshot(deviceId));
                StartSave(deviceId, label, r.Quantity, r.SubmissionGuid, r.SubmittedAtUtc ?? e.TimestampUtc);
                break;
        }
    }

    /// <summary>Retries every entry whose save failed and that is not shown on its device for a manual retry.</summary>
    public int RetryUnsaved()
    {
        var entries = _buffers.BeginRetryUnsaved();
        foreach (var u in entries)
            StartSave(u.DeviceId, $"Device #{u.DeviceId}", u.Quantity, u.SubmissionGuid, u.SubmittedAtUtc);
        if (entries.Count > 0) _logger.LogWarning("Retrying {Count} unsaved submission(s)", entries.Count);
        return entries.Count;
    }

    private void StartSave(int deviceId, string label, int quantity, Guid guid, DateTime submittedAtUtc)
    {
        Interlocked.Increment(ref _saving);
        _ = Task.Run(async () =>
        {
            try
            {
                var outcome = await _submissions.SubmitAsync(deviceId, quantity, guid, submittedAtUtc);
                switch (outcome.Kind)
                {
                    case SubmissionOutcomeKind.Saved:
                    case SubmissionOutcomeKind.AlreadySaved:
                        _buffers.CompleteSubmission(deviceId, guid, true, $"Saved {quantity}");
                        break;

                    case SubmissionOutcomeKind.Rejected:
                        _buffers.CompleteSubmission(deviceId, guid, true, $"NOT recorded: {outcome.Error}");
                        _events.PublishNotice(NoticeSeverity.Error, $"{label}: quantity {quantity} NOT recorded – {outcome.Error}", deviceId);
                        break;

                    default:
                        var restored = _buffers.CompleteSubmission(deviceId, guid, false, "NOT SAVED – press Enter to retry");
                        _events.PublishNotice(NoticeSeverity.Error,
                            $"{label}: quantity {quantity} could NOT be saved ({outcome.Error}). " +
                            (restored ? "Value kept on the device – press Enter to retry." : "Kept as unsaved; it is retried automatically."), deviceId);
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected failure saving submission for {Device}", label);
                _buffers.CompleteSubmission(deviceId, guid, false, "NOT SAVED – press Enter to retry");
            }
            finally
            {
                _events.PublishBuffer(_buffers.GetSnapshot(deviceId));
                Interlocked.Decrement(ref _saving);
            }
        });
    }

    private void OnDeviceStatusChanged(int deviceId, ConnectionStatus oldStatus, ConnectionStatus newStatus)
    {
        if (oldStatus != ConnectionStatus.Connected || newStatus == ConnectionStatus.Connected) return;
        var discarded = _buffers.ResetDevice(deviceId);
        _events.PublishBuffer(_buffers.GetSnapshot(deviceId));
        if (discarded.Length > 0)
        {
            _logger.LogWarning("Device {DeviceId} left Connected state with partial input '{Text}'; discarded (no Enter was pressed)", deviceId, discarded);
            Track(_submissions.RecordRejectionAsync(deviceId, discarded, "device disconnected before Enter"));
        }
    }

    private void ThrottledNotice(string key, string message)
    {
        var now = DateTime.UtcNow;
        lock (_noticeThrottle)
        {
            if (_noticeThrottle.TryGetValue(key, out var last) && now - last < TimeSpan.FromSeconds(10)) return;
            _noticeThrottle[key] = now;
        }
        _events.PublishNotice(NoticeSeverity.Warning, message);
    }

    private void Track(Task t) =>
        t.ContinueWith(x => _logger.LogWarning(x.Exception, "Background write failed"), TaskContinuationOptions.OnlyOnFaulted);

    public async ValueTask DisposeAsync()
    {
        try { _source.Stop(); } catch (Exception ex) { _logger.LogWarning(ex, "Stopping input source failed"); }
        _source.KeyReceived -= OnKey;
        _source.DeviceChanged -= OnDeviceChange;
        _mapping.DeviceStatusChanged -= OnDeviceStatusChanged;
        try { await DrainAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
        _channel.Writer.TryComplete();
        _cts.Cancel();
        if (_worker is not null) await Task.WhenAny(_worker, Task.Delay(2000));
        if (_reconciler is not null) await Task.WhenAny(_reconciler, Task.Delay(1000));
        _cts.Dispose();
    }
}
