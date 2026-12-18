using QuantityTracker.Core.Models;

namespace QuantityTracker.Core.Devices;

public enum MatchOutcome
{
    /// <summary>Unambiguously identified as a registered device. Input is routed.</summary>
    Matched,
    /// <summary>Not registered. Input is ignored.</summary>
    Unregistered,
    /// <summary>Plausibly a registered device (moved / replaced / different model in port). Input is ignored until an admin confirms.</summary>
    NeedsConfirmation,
    /// <summary>Ambiguous identity. Input is ignored.</summary>
    Conflict,
}

public enum MatchChange
{
    None,
    MovedPort,
    ReplacedInPort,
    IdentityRefreshed,
}

public sealed record MatchDecision(
    PhysicalDevice Device,
    MatchOutcome Outcome,
    int? DeviceId,
    int? CandidateDeviceId,
    MatchChange Change,
    string Reason);

public sealed record MatchResult(
    IReadOnlyList<MatchDecision> Decisions,
    IReadOnlyDictionary<int, ConnectionStatus> RegisteredStatus,
    IReadOnlyDictionary<int, string> RegisteredReason);

/// <summary>
/// Pure, deterministic matching of connected physical devices to registered devices.
/// Design rule: never route input from a device unless exactly one registration claims it and that
/// registration is claimed by exactly one connected device. Everything else needs an administrator.
/// </summary>
public static class DeviceMatcher
{
    private enum Strength { None, Confirm, Strong }

    private readonly record struct Eval(Strength Strength, MatchChange Change, string Reason);

    public static MatchResult Match(IReadOnlyList<Device> registered, IReadOnlyList<PhysicalDevice> connected, bool autoAcceptSamePortReplacement)
    {
        var active = registered.Where(d => !d.IsRetired).ToList();
        var evals = new Dictionary<(string Key, int Id), Eval>();

        foreach (var p in connected)
            foreach (var d in active)
            {
                var e = Evaluate(d, p, autoAcceptSamePortReplacement);
                if (e.Strength != Strength.None) evals[(p.PhysicalKey, d.Id)] = e;
            }

        // A unit of the same model in the registered port is only an unambiguous replacement if the
        // originally registered unit (same serial) is not connected somewhere else at the same time.
        foreach (var kv in evals.Where(k => k.Value is { Strength: Strength.Strong, Change: MatchChange.ReplacedInPort }).ToList())
        {
            var d = active.First(x => x.Id == kv.Key.Id);
            if (connected.Any(p => p.PhysicalKey != kv.Key.Key && SerialEq(d, p.Primary) && ModelEq(d, p.Primary)))
                evals[kv.Key] = new Eval(Strength.Confirm, MatchChange.None,
                    $"{d.LogicalDeviceId}'s original unit is connected on another port while a different unit occupies its registered port");
        }

        var strongByPhysical = evals.Where(e => e.Value.Strength == Strength.Strong).GroupBy(e => e.Key.Key)
            .ToDictionary(g => g.Key, g => g.Select(x => (Id: x.Key.Id, x.Value.Change)).ToList());
        var strongByDevice = evals.Where(e => e.Value.Strength == Strength.Strong).GroupBy(e => e.Key.Id)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Key.Key).ToList());

        string Label(int id) => active.First(d => d.Id == id).LogicalDeviceId;

        var decisions = new List<MatchDecision>();
        foreach (var p in connected)
        {
            var strong = strongByPhysical.GetValueOrDefault(p.PhysicalKey) ?? [];
            if (strong.Count == 1 && strongByDevice[strong[0].Id].Count == 1)
            {
                var (id, change) = strong[0];
                decisions.Add(new(p, MatchOutcome.Matched, id, null, change, change switch
                {
                    MatchChange.MovedPort => $"{Label(id)} moved to a different USB port (identified by serial number)",
                    MatchChange.ReplacedInPort => $"A different unit of the same model was plugged into {Label(id)}'s registered port",
                    _ => $"Identified as {Label(id)}",
                }));
            }
            else if (strong.Count > 1)
            {
                decisions.Add(new(p, MatchOutcome.Conflict, null, strong[0].Id, MatchChange.None,
                    $"Matches several registrations: {string.Join(", ", strong.Select(s => Label(s.Id)))}"));
            }
            else if (strong.Count == 1)
            {
                decisions.Add(new(p, MatchOutcome.Conflict, null, strong[0].Id, MatchChange.None,
                    $"Several connected devices match {Label(strong[0].Id)} (identical identity)"));
            }
            else
            {
                var confirm = evals.Where(e => e.Key.Key == p.PhysicalKey && e.Value.Strength == Strength.Confirm).ToList();
                if (confirm.Count > 0)
                {
                    decisions.Add(new(p, MatchOutcome.NeedsConfirmation, null, confirm[0].Key.Id, MatchChange.None,
                        string.Join("; ", confirm.Select(c => c.Value.Reason))));
                }
                else
                {
                    decisions.Add(new(p, MatchOutcome.Unregistered, null, null, MatchChange.None, "Not registered"));
                }
            }
        }

        SuggestMovedSerialLessDevices(active, decisions, evals);

        var status = new Dictionary<int, ConnectionStatus>();
        var reasons = new Dictionary<int, string>();
        foreach (var d in active)
        {
            var matched = decisions.FirstOrDefault(x => x.Outcome == MatchOutcome.Matched && x.DeviceId == d.Id);
            if (matched is not null)
            {
                status[d.Id] = ConnectionStatus.Connected;
                reasons[d.Id] = matched.Reason;
                continue;
            }
            var conflict = decisions.FirstOrDefault(x => x.Outcome == MatchOutcome.Conflict &&
                evals.TryGetValue((x.Device.PhysicalKey, d.Id), out var e) && e.Strength == Strength.Strong);
            if (conflict is not null)
            {
                status[d.Id] = ConnectionStatus.Conflict;
                reasons[d.Id] = conflict.Reason;
                continue;
            }
            var pending = decisions.FirstOrDefault(x => x.Outcome == MatchOutcome.NeedsConfirmation && evals.ContainsKey((x.Device.PhysicalKey, d.Id)));
            if (pending is not null)
            {
                status[d.Id] = ConnectionStatus.NeedsConfirmation;
                reasons[d.Id] = evals[(pending.Device.PhysicalKey, d.Id)].Reason;
                continue;
            }
            status[d.Id] = ConnectionStatus.Disconnected;
            reasons[d.Id] = "Not connected";
        }

        return new MatchResult(decisions, status, reasons);
    }

    /// <summary>
    /// A numpad without a serial number that is moved to another port cannot be recognised. When the
    /// situation is unambiguous (exactly one unrecognised unit and exactly one free, port-bound
    /// registration of the same model) it is offered as a candidate: it still records nothing until an
    /// administrator confirms it.
    /// </summary>
    private static void SuggestMovedSerialLessDevices(List<Device> active, List<MatchDecision> decisions, Dictionary<(string Key, int Id), Eval> evals)
    {
        var claimed = new HashSet<int>(evals.Keys.Select(k => k.Id));
        var free = active.Where(d => !claimed.Contains(d.Id) && d.BindingMode == BindingMode.UsbPort && d.VendorId is not null).ToList();
        if (free.Count == 0) return;

        var unregistered = decisions.Where(x => x.Outcome == MatchOutcome.Unregistered).ToList();
        foreach (var u in unregistered)
        {
            var sameModelFree = free.Where(d => ModelEq(d, u.Device.Primary)).ToList();
            if (sameModelFree.Count != 1) continue;
            var d = sameModelFree[0];
            if (unregistered.Count(o => ModelEq(d, o.Device.Primary)) != 1) continue;

            var reason = $"Unrecognised {u.Device.Primary.VidPid} unit; {d.LogicalDeviceId} (same model, registered at {d.HubPortLabel}) is not connected. " +
                         $"If this is {d.LogicalDeviceId} moved to another port, confirm it.";
            decisions[decisions.IndexOf(u)] = u with { Outcome = MatchOutcome.NeedsConfirmation, CandidateDeviceId = d.Id, Reason = reason };
            evals[(u.Device.PhysicalKey, d.Id)] = new Eval(Strength.Confirm, MatchChange.None,
                $"Possibly moved to another port ({u.Device.Primary.UsbLocationInfo ?? u.Device.Primary.UsbLocationPath ?? "unknown"}) – confirm in Device Configuration");
        }
    }

    private static Eval Evaluate(Device d, PhysicalDevice phys, bool autoAcceptReplacement)
    {
        var p = phys.Primary;
        var portEq = !string.IsNullOrEmpty(d.UsbLocationPath) && Eq(d.UsbLocationPath, p.UsbLocationPath);
        var modelEq = ModelEq(d, p);
        var serialBoth = d.SerialNumber is not null && p.SerialNumber is not null;
        var serialEq = serialBoth && Eq(d.SerialNumber, p.SerialNumber);
        var serialDiff = serialBoth && !serialEq;
        var instEq = (d.UsbDeviceInstanceId is not null && Eq(d.UsbDeviceInstanceId, p.UsbDeviceInstanceId))
                     || phys.Interfaces.Any(i => d.PnpInstanceId is not null && Eq(d.PnpInstanceId, i.InterfaceInstanceId))
                     || phys.Interfaces.Any(i => d.RawInputDeviceName is not null && Eq(d.RawInputDeviceName, i.RawInputDeviceName));

        var mode = d.BindingMode;
        if (mode == BindingMode.UsbPort && string.IsNullOrEmpty(d.UsbLocationPath)) mode = BindingMode.PnpInstance;
        if (mode == BindingMode.DeviceSerial && d.SerialNumber is null) mode = BindingMode.PnpInstance;

        switch (mode)
        {
            case BindingMode.UsbPort:
                if (portEq && modelEq && !serialDiff)
                    return new(Strength.Strong, instEq ? MatchChange.None : MatchChange.IdentityRefreshed, "Registered port");
                if (portEq && modelEq && serialDiff)
                    return autoAcceptReplacement
                        ? new(Strength.Strong, MatchChange.ReplacedInPort, "Replacement unit in registered port")
                        : new(Strength.Confirm, MatchChange.None, $"A different unit (serial {p.SerialNumber}) is in {d.LogicalDeviceId}'s registered port");
                if (portEq)
                    return new(Strength.Confirm, MatchChange.None, $"A different device model ({p.VidPid}) is in {d.LogicalDeviceId}'s registered port");
                if (modelEq && serialEq)
                    return new(Strength.Confirm, MatchChange.None, $"{d.LogicalDeviceId} (serial {p.SerialNumber}) detected on a different USB port");
                return new(Strength.None, MatchChange.None, "");

            case BindingMode.DeviceSerial:
                if (serialEq && modelEq)
                    return new(Strength.Strong, portEq || string.IsNullOrEmpty(p.UsbLocationPath) ? MatchChange.None : MatchChange.MovedPort, "Serial number");
                if (portEq && modelEq)
                    return new(Strength.Confirm, MatchChange.None, $"A different unit is in the port last used by {d.LogicalDeviceId}");
                return new(Strength.None, MatchChange.None, "");

            default: // PnpInstance
                if (instEq) return new(Strength.Strong, MatchChange.None, "PnP instance");
                if (portEq && modelEq)
                    return new(Strength.Confirm, MatchChange.None, $"Same model in the port last used by {d.LogicalDeviceId}");
                return new(Strength.None, MatchChange.None, "");
        }
    }

    private static bool SerialEq(Device d, HardwareIdentity p) =>
        d.SerialNumber is not null && p.SerialNumber is not null && Eq(d.SerialNumber, p.SerialNumber);

    private static bool ModelEq(Device d, HardwareIdentity p)
    {
        if (d.VendorId is not null && p.VendorId is not null)
            return Eq(d.VendorId, p.VendorId) && Eq(d.ProductId, p.ProductId);
        return d.HardwareId is not null && Eq(d.HardwareId, p.HardwareId);
    }

    private static bool Eq(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Copies a connected device's hardware identity onto a registration.</summary>
    public static void ApplyIdentity(Device d, HardwareIdentity p)
    {
        d.RawInputDeviceName = p.RawInputDeviceName;
        d.PnpInstanceId = p.InterfaceInstanceId;
        d.UsbDeviceInstanceId = p.UsbDeviceInstanceId;
        d.HardwareId = p.HardwareId;
        d.VendorId = p.VendorId;
        d.ProductId = p.ProductId;
        d.SerialNumber = p.SerialNumber;
        d.UsbLocationPath = p.UsbLocationPath;
        d.UsbLocationInfo = p.UsbLocationInfo;
        d.ContainerId = p.ContainerId;
    }

    public static bool IdentityDiffers(Device d, HardwareIdentity p) =>
        !string.Equals(d.RawInputDeviceName, p.RawInputDeviceName, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(d.PnpInstanceId, p.InterfaceInstanceId, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(d.UsbDeviceInstanceId, p.UsbDeviceInstanceId, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(d.UsbLocationPath, p.UsbLocationPath, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(d.SerialNumber, p.SerialNumber, StringComparison.OrdinalIgnoreCase);

    public static BindingMode DefaultBinding(HardwareIdentity p) =>
        !string.IsNullOrEmpty(p.UsbLocationPath) ? BindingMode.UsbPort
        : p.SerialNumber is not null ? BindingMode.DeviceSerial
        : BindingMode.PnpInstance;
}
