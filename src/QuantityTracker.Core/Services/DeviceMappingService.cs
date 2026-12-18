using Microsoft.Extensions.Logging;
using QuantityTracker.Core.Devices;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Core.Services;

/// <summary>
/// Runtime registry: which Raw Input handles are connected, which physical device each belongs to, and which
/// registration (if any) each physical device is unambiguously matched to.
/// All state is guarded by one lock; database writes are enqueued (FIFO) while holding it so persisted connection
/// states are applied in the same order they were decided. Events are raised after the lock is released.
/// </summary>
public sealed class DeviceMappingService : IDeviceMappingService
{
    private readonly object _gate = new();
    private readonly Dictionary<nint, HardwareIdentity> _interfaces = new();
    private readonly Dictionary<string, MatchDecision> _byPhysical = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, (ConnectionStatus Status, string? Reason)> _status = new();
    private List<Device> _registered = [];

    private readonly IDeviceRepository _repo;
    private readonly IDeviceDiscoveryService _discovery;
    private readonly ISettingsService _settings;
    private readonly AppEvents _events;
    private readonly RuntimeContext _context;
    private readonly IClock _clock;
    private readonly ILogger<DeviceMappingService> _logger;

    public event Action<int, ConnectionStatus, ConnectionStatus>? DeviceStatusChanged;

    public DeviceMappingService(IDeviceRepository repo, IDeviceDiscoveryService discovery, ISettingsService settings,
        AppEvents events, RuntimeContext context, IClock clock, ILogger<DeviceMappingService> logger)
    {
        _repo = repo;
        _discovery = discovery;
        _settings = settings;
        _events = events;
        _context = context;
        _clock = clock;
        _logger = logger;
        _events.DataChanged += what =>
        {
            if (what is "operators" or "settings")
                _ = ReloadAsync().ContinueWith(t => _logger.LogError(t.Exception, "Reload failed"), TaskContinuationOptions.OnlyOnFaulted);
        };
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var regs = await _repo.GetAllAsync(false, ct);
        var ids = _discovery.EnumerateKeyboards();
        List<Action> after;
        lock (_gate)
        {
            _registered = regs.ToList();
            _status.Clear();
            foreach (var d in _registered) _status[d.Id] = (d.ConnectionStatus, null);
            _interfaces.Clear();
            foreach (var i in ids) _interfaces[i.DeviceHandle] = i;
            after = RematchLocked();
        }
        _logger.LogInformation("Device mapping initialised: {Registered} registered devices, {Interfaces} keyboard interfaces connected", regs.Count, ids.Count);
        Raise(after);
    }

    public async Task ReloadAsync(CancellationToken ct = default)
    {
        var regs = await _repo.GetAllAsync(false, ct);
        List<Action> after;
        lock (_gate)
        {
            _registered = regs.ToList();
            foreach (var d in _registered.Where(d => !_status.ContainsKey(d.Id))) _status[d.Id] = (d.ConnectionStatus, null);
            foreach (var gone in _status.Keys.Where(id => _registered.All(d => d.Id != id)).ToList()) _status.Remove(gone);
            after = RematchLocked();
        }
        Raise(after);
    }

    public RouteResult Route(nint deviceHandle)
    {
        if (deviceHandle == 0) return RouteResult.Unknown; // injected input (SendInput, on-screen keyboard...)
        List<Action>? after = null;
        RouteResult result;
        lock (_gate)
        {
            if (!_interfaces.TryGetValue(deviceHandle, out var id))
            {
                var resolved = _discovery.Resolve(deviceHandle);
                if (resolved is null) return RouteResult.Unknown;
                _interfaces[deviceHandle] = id = resolved;
                after = RematchLocked();
            }
            result = RouteLocked(id);
        }
        if (after is not null) Raise(after);
        return result;
    }

    private RouteResult RouteLocked(HardwareIdentity id)
    {
        var decision = _byPhysical.GetValueOrDefault(id.PhysicalKey);
        if (decision is { Outcome: MatchOutcome.Matched, DeviceId: int deviceId })
        {
            var d = _registered.FirstOrDefault(x => x.Id == deviceId);
            return new RouteResult(id, decision, deviceId, d?.LogicalDeviceId);
        }
        return new RouteResult(id, decision, null, null);
    }

    public void OnDeviceArrived(nint deviceHandle)
    {
        var resolved = _discovery.Resolve(deviceHandle);
        if (resolved is null)
        {
            _logger.LogWarning("Arrived device {Handle:X} could not be resolved", (long)deviceHandle);
            return;
        }
        List<Action> after;
        lock (_gate)
        {
            _interfaces[deviceHandle] = resolved;
            after = RematchLocked();
        }
        _logger.LogInformation("Keyboard interface arrived: {Handle:X} {Name} loc={Loc}", (long)deviceHandle, resolved.RawInputDeviceName, resolved.UsbLocationPath);
        Raise(after);
    }

    public void OnDeviceRemoved(nint deviceHandle)
    {
        List<Action> after;
        lock (_gate)
        {
            if (!_interfaces.Remove(deviceHandle, out var removed)) return;
            _logger.LogInformation("Keyboard interface removed: {Handle:X} {Name}", (long)deviceHandle, removed.RawInputDeviceName);
            after = RematchLocked();
        }
        Raise(after);
    }

    public void Reconcile()
    {
        var current = _discovery.GetConnectedHandles().ToHashSet();
        List<nint> stale, missing;
        lock (_gate)
        {
            stale = _interfaces.Keys.Where(h => !current.Contains(h)).ToList();
            missing = current.Where(h => !_interfaces.ContainsKey(h)).ToList();
        }
        if (stale.Count == 0 && missing.Count == 0) return;

        var resolved = missing.Select(_discovery.Resolve).Where(r => r is not null).Cast<HardwareIdentity>().ToList();
        List<Action> after;
        lock (_gate)
        {
            foreach (var h in stale) _interfaces.Remove(h);
            foreach (var r in resolved) _interfaces[r.DeviceHandle] = r;
            after = RematchLocked();
        }
        _logger.LogInformation("Reconciled device list: {Stale} stale, {Missing} missing interfaces", stale.Count, resolved.Count);
        Raise(after);
    }

    public IReadOnlyList<RegisteredDeviceState> GetRegisteredStates()
    {
        lock (_gate)
        {
            return _registered.Select(d =>
            {
                var (status, reason) = _status.GetValueOrDefault(d.Id, (ConnectionStatus.Unknown, null));
                var phys = _byPhysical.Values.FirstOrDefault(x => x.DeviceId == d.Id || (x.DeviceId is null && x.CandidateDeviceId == d.Id));
                return new RegisteredDeviceState(d.Clone(), status, reason, phys?.Device.PhysicalKey);
            }).OrderBy(s => s.Device.LogicalDeviceId, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public IReadOnlyList<MatchDecision> GetPhysicalDevices()
    {
        lock (_gate) return _byPhysical.Values.OrderBy(d => d.Device.Primary.UsbLocationPath ?? d.Device.PhysicalKey).ToList();
    }

    public IReadOnlyList<HardwareIdentity> GetInterfaces()
    {
        lock (_gate) return _interfaces.Values.ToList();
    }

    public async Task<Device> RegisterAsync(string physicalKey, DeviceRegistrationRequest request, CancellationToken ct = default)
    {
        PhysicalDevice phys;
        lock (_gate)
        {
            var decision = _byPhysical.GetValueOrDefault(physicalKey)
                ?? throw new DomainValidationException("The selected numpad is no longer connected. Reconnect it and identify it again.");
            if (decision.Outcome == MatchOutcome.Matched)
                throw new DomainValidationException($"This numpad is already registered as {_registered.First(d => d.Id == decision.DeviceId).LogicalDeviceId}.");
            phys = decision.Device;
        }

        Validate(request);
        var device = new Device
        {
            LogicalDeviceId = request.LogicalDeviceId.Trim(),
            FriendlyName = Clean(request.FriendlyName) ?? phys.Primary.Description,
            Location = Clean(request.Location),
            HubLabel = Clean(request.HubLabel),
            PortLabel = Clean(request.PortLabel),
            BindingMode = request.BindingMode ?? DeviceMatcher.DefaultBinding(phys.Primary),
            ConnectionStatus = ConnectionStatus.Unknown,
        };
        DeviceMatcher.ApplyIdentity(device, phys.Primary);
        if (device.BindingMode == BindingMode.UsbPort && string.IsNullOrEmpty(device.UsbLocationPath))
            throw new DomainValidationException("Windows does not expose a USB location for this device, so it cannot be bound to a port. Use 'Device serial' or 'PnP instance' binding.");
        if (device.BindingMode == BindingMode.DeviceSerial && device.SerialNumber is null)
            throw new DomainValidationException("This device does not report a usable serial number. Use 'USB port' or 'PnP instance' binding.");

        var saved = await _repo.AddAsync(device, request.OperatorId, _context.UserName, ct);
        _logger.LogInformation("Registered {Logical} ({Binding}) at {Loc}", saved.LogicalDeviceId, saved.BindingMode, saved.UsbLocationPath);
        await ReloadAsync(ct);
        _events.PublishDataChanged("devices");
        return saved;
    }

    public async Task UpdateRegistrationAsync(int deviceId, DeviceRegistrationRequest request, CancellationToken ct = default)
    {
        Validate(request);
        Device current;
        lock (_gate) current = _registered.FirstOrDefault(d => d.Id == deviceId)?.Clone() ?? throw new DomainValidationException("Device not found.");
        var binding = request.BindingMode ?? current.BindingMode;
        if (binding == BindingMode.UsbPort && string.IsNullOrEmpty(current.UsbLocationPath))
            throw new DomainValidationException("This device has no known USB location; port binding is not possible.");
        if (binding == BindingMode.DeviceSerial && current.SerialNumber is null)
            throw new DomainValidationException("This device has no usable serial number; serial binding is not possible.");

        await _repo.UpdateLabelsAsync(deviceId, request.LogicalDeviceId.Trim(), Clean(request.FriendlyName), Clean(request.Location),
            Clean(request.HubLabel), Clean(request.PortLabel), binding, _context.UserName, ct);
        if (current.AssignedOperatorId != request.OperatorId)
            await _repo.AssignOperatorAsync(deviceId, request.OperatorId, _context.UserName, ct);
        await ReloadAsync(ct);
        _events.PublishDataChanged("devices");
    }

    public async Task RebindAsync(int deviceId, string physicalKey, CancellationToken ct = default)
    {
        HardwareIdentity primary;
        lock (_gate)
        {
            var decision = _byPhysical.GetValueOrDefault(physicalKey)
                ?? throw new DomainValidationException("The selected device is no longer connected.");
            if (decision.Outcome == MatchOutcome.Matched && decision.DeviceId != deviceId)
                throw new DomainValidationException($"That device is already mapped to {_registered.First(d => d.Id == decision.DeviceId).LogicalDeviceId}. Remove or rebind that registration first.");
            primary = decision.Device.Primary;
        }
        await _repo.UpdateIdentityAsync(deviceId, primary, DeviceEventType.Rebound,
            $"Administrator {_context.UserName} confirmed mapping to {primary.UsbLocationPath ?? primary.RawInputDeviceName}", ct);
        await ReloadAsync(ct);
        _events.PublishDataChanged("devices");
    }

    public async Task RetireAsync(int deviceId, CancellationToken ct = default)
    {
        await _repo.RetireAsync(deviceId, _context.UserName, ct);
        await ReloadAsync(ct);
        _events.PublishDataChanged("devices");
    }

    private static void Validate(DeviceRegistrationRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.LogicalDeviceId)) throw new DomainValidationException("Device ID (e.g. USB-01) is required.");
        if (r.LogicalDeviceId.Trim().Length > 50) throw new DomainValidationException("Device ID is too long.");
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Recomputes all matches. Must be called with the lock held. Returns callbacks to run after releasing it.</summary>
    private List<Action> RematchLocked()
    {
        var after = new List<Action>();
        var physical = PhysicalDevice.Group(_interfaces.Values);
        var result = DeviceMatcher.Match(_registered, physical, _settings.Current.AutoAcceptSamePortReplacement);

        _byPhysical.Clear();
        foreach (var d in result.Decisions) _byPhysical[d.Device.PhysicalKey] = d;

        // Identity updates for matched devices (moved / replaced / refreshed handles and instance IDs).
        foreach (var decision in result.Decisions.Where(x => x.Outcome == MatchOutcome.Matched))
        {
            var d = _registered.First(x => x.Id == decision.DeviceId);
            var p = decision.Device.Primary;
            if (!DeviceMatcher.IdentityDiffers(d, p) && decision.Change == MatchChange.None) continue;

            DeviceEventType? evt = decision.Change switch
            {
                MatchChange.MovedPort => DeviceEventType.MovedPort,
                MatchChange.ReplacedInPort => DeviceEventType.ReplacedInPort,
                _ => null,
            };
            var details = evt is null ? null : $"{decision.Reason}. New location: {p.UsbLocationPath}; serial: {p.SerialNumber ?? "n/a"}";
            DeviceMatcher.ApplyIdentity(d, p);
            Track(_repo.UpdateIdentityAsync(d.Id, p, evt, details));
            if (evt is not null)
            {
                var label = d.LogicalDeviceId;
                after.Add(() => _events.PublishNotice(NoticeSeverity.Warning, $"{label}: {details}", d.Id));
            }
        }

        // Connection status transitions.
        var now = _clock.UtcNow;
        foreach (var d in _registered)
        {
            var newStatus = result.RegisteredStatus.GetValueOrDefault(d.Id, ConnectionStatus.Disconnected);
            var reason = result.RegisteredReason.GetValueOrDefault(d.Id);
            var (oldStatus, _) = _status.GetValueOrDefault(d.Id, (ConnectionStatus.Unknown, null));
            _status[d.Id] = (newStatus, reason);
            if (oldStatus == newStatus) continue;

            d.ConnectionStatus = newStatus;
            if (newStatus == ConnectionStatus.Connected || oldStatus == ConnectionStatus.Connected) d.LastSeenAt = now;
            Track(_repo.SetConnectionStatusAsync(d.Id, newStatus, now, reason));
            var id = d.Id;
            var label = d.LogicalDeviceId;
            after.Add(() => DeviceStatusChanged?.Invoke(id, oldStatus, newStatus));
            if (oldStatus != ConnectionStatus.Unknown || newStatus != ConnectionStatus.Disconnected)
            {
                var sev = newStatus switch
                {
                    ConnectionStatus.Connected => NoticeSeverity.Success,
                    ConnectionStatus.Disconnected => NoticeSeverity.Warning,
                    _ => NoticeSeverity.Error,
                };
                var msg = newStatus switch
                {
                    ConnectionStatus.Connected => $"{label} connected",
                    ConnectionStatus.Disconnected => $"{label} disconnected",
                    ConnectionStatus.NeedsConfirmation => $"{label} needs administrator confirmation: {reason}",
                    _ => $"{label} identity conflict: {reason}",
                };
                after.Add(() => _events.PublishNotice(sev, msg, id));
            }
        }

        after.Add(_events.PublishDevicesChanged);
        return after;
    }

    private void Track(Task t) =>
        t.ContinueWith(x => _logger.LogError(x.Exception, "Persisting device state failed"), TaskContinuationOptions.OnlyOnFaulted);

    private void Raise(List<Action> actions)
    {
        foreach (var a in actions)
        {
            try { a(); }
            catch (Exception ex) { _logger.LogError(ex, "Device event handler failed"); }
        }
    }
}
