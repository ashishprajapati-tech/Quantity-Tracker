using Microsoft.Extensions.Logging;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;

namespace QuantityTracker.Core.Simulation;

public sealed record BurstResult(int Entries, long ExpectedQuantity, long RecordedQuantityDelta, int RecordedEntriesDelta, IReadOnlyList<string> Mismatches)
{
    public bool Passed => Mismatches.Count == 0 && ExpectedQuantity == RecordedQuantityDelta && Entries == RecordedEntriesDelta;
}

/// <summary>
/// Drives the simulator through the real services (operator service, device mapping, pipeline, repositories).
/// Only available when the application runs in Simulation Mode against the separate simulation database.
/// </summary>
public sealed class SimulationService(
    SimulatedKeyboardSource source,
    IDeviceMappingService mapping,
    IOperatorService operators,
    ISubmissionRepository submissions,
    InputPipeline pipeline,
    ILogger<SimulationService> logger)
{
    public SimulatedKeyboardSource Source => source;

    /// <summary>Recreates virtual hardware for simulated registrations persisted in the simulation database (call before the pipeline starts).</summary>
    public void RestoreVirtualHardware(IEnumerable<Device> registered)
    {
        foreach (var d in registered.Where(d => !d.IsRetired))
        {
            var loc = SimulatedKeyboardSource.ParseLocation(d.UsbLocationPath);
            if (loc is null) continue;
            if (source.Devices.Any(s => s.Hub == loc.Value.Hub && s.Port == loc.Value.Port)) continue;
            source.AddDevice(loc.Value.Hub, loc.Value.Port, d.SerialNumber, d.VendorId ?? "FFFF", d.ProductId ?? "0001");
        }
    }

    /// <summary>Creates <paramref name="count"/> virtual numpads (identical VID/PID, no serial: distinguished only by port), operators and registrations.</summary>
    public async Task SeedAsync(int count = 15, CancellationToken ct = default)
    {
        var existingOps = await operators.GetOperatorsAsync(true, ct);
        var registered = mapping.GetRegisteredStates();
        for (var i = 1; i <= count; i++)
        {
            var hub = (i - 1) / 8 + 1;
            var port = (i - 1) % 8 + 1;
            var room = $"Room {(i - 1) / 5 + 1}";
            var code = $"SIM-{i:000}";

            var op = existingOps.FirstOrDefault(o => o.Operator.EmployeeCode == code)?.Operator
                     ?? await operators.AddAsync(code, $"Operator {(char)('A' + i - 1)}", room, ct);

            var logical = $"USB-{i:00}";
            if (registered.Any(r => r.Device.LogicalDeviceId == logical)) continue;

            var dev = source.Devices.FirstOrDefault(s => s.Hub == hub && s.Port == port) ?? source.AddDevice(hub, port);
            if (!dev.IsConnected) source.Connect(dev);
            await pipeline.DrainAsync();

            var phys = mapping.GetPhysicalDevices().FirstOrDefault(p => p.Device.Primary.DeviceHandle == dev.Handle)
                       ?? throw new InvalidOperationException($"Virtual device at hub {hub} port {port} was not discovered.");
            if (phys.Outcome == Devices.MatchOutcome.Matched) continue;

            await mapping.RegisterAsync(phys.Device.PhysicalKey,
                new DeviceRegistrationRequest(logical, $"Virtual numpad {i:00}", op.Id, room, $"Hub {hub}", $"Port {port}", BindingMode.UsbPort), ct);
        }
        logger.LogInformation("Simulation seeded with {Count} virtual numpads", count);
    }

    public SimulatedDevice? FindByLogicalId(string logicalId)
    {
        var state = mapping.GetRegisteredStates().FirstOrDefault(s => s.Device.LogicalDeviceId == logicalId);
        var loc = SimulatedKeyboardSource.ParseLocation(state?.Device.UsbLocationPath);
        return loc is null ? null : source.Devices.FirstOrDefault(d => d.Hub == loc.Value.Hub && d.Port == loc.Value.Port);
    }

    /// <summary>
    /// Every connected, mapped virtual numpad types <paramref name="rounds"/> random quantities concurrently
    /// (one task per device, interleaved key events), then verifies the database totals moved by exactly the expected amounts.
    /// </summary>
    public async Task<BurstResult> RunConcurrentBurstAsync(int rounds, int maxQuantity, CancellationToken ct = default)
    {
        var states = mapping.GetRegisteredStates().Where(s => s.Status == ConnectionStatus.Connected && s.Device.AssignedOperatorId is not null).ToList();
        var targets = states.Select(s => (State: s, Sim: FindByLogicalId(s.Device.LogicalDeviceId)))
            .Where(t => t.Sim is { IsConnected: true }).ToList();
        if (targets.Count == 0) throw new DomainValidationException("No connected virtual numpads with an assigned operator. Seed the simulation first.");

        await pipeline.DrainAsync();
        var before = (await submissions.GetDeviceStatsAsync(null, null, ct)).ToDictionary(s => s.DeviceId);
        var expected = new Dictionary<int, (int Count, long Qty)>();

        var tasks = targets.Select(t => Task.Run(async () =>
        {
            var rnd = new Random(t.State.Device.Id * 7919 + Environment.TickCount);
            var count = 0;
            long qty = 0;
            for (var r = 0; r < rounds; r++)
            {
                var q = rnd.Next(1, Math.Max(2, maxQuantity + 1));
                foreach (var ch in q.ToString())
                {
                    source.Press(t.Sim!, SimulatedKeyboardSource.DigitScanCode(ch));
                    await Task.Yield();
                }
                source.Enter(t.Sim!);
                count++;
                qty += q;
                await Task.Delay(rnd.Next(0, 3), ct);
            }
            lock (expected) expected[t.State.Device.Id] = (count, qty);
        }, ct)).ToList();
        await Task.WhenAll(tasks);
        await pipeline.DrainAsync(TimeSpan.FromSeconds(60));

        var after = (await submissions.GetDeviceStatsAsync(null, null, ct)).ToDictionary(s => s.DeviceId);
        var mismatches = new List<string>();
        long recordedQty = 0;
        var recordedCount = 0;
        foreach (var (id, exp) in expected)
        {
            var b = before.GetValueOrDefault(id) ?? new DeviceStat(id, 0, 0);
            var a = after.GetValueOrDefault(id) ?? new DeviceStat(id, 0, 0);
            var dc = a.Count - b.Count;
            var dq = a.Quantity - b.Quantity;
            recordedCount += dc;
            recordedQty += dq;
            if (dc != exp.Count || dq != exp.Qty)
            {
                var label = targets.First(t => t.State.Device.Id == id).State.Device.LogicalDeviceId;
                mismatches.Add($"{label}: expected {exp.Count} entries / {exp.Qty} qty, recorded {dc} / {dq}");
            }
        }

        var result = new BurstResult(expected.Values.Sum(v => v.Count), expected.Values.Sum(v => v.Qty), recordedQty, recordedCount, mismatches);
        logger.LogInformation("Simulation burst: {Entries} entries, expected {Expected}, recorded {Recorded}, passed={Passed}",
            result.Entries, result.ExpectedQuantity, result.RecordedQuantityDelta, result.Passed);
        return result;
    }
}
