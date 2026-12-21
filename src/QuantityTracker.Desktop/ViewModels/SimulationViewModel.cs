using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Core.Input;
using QuantityTracker.Core.Services;
using QuantityTracker.Core.Simulation;
using QuantityTracker.Desktop.Services;

namespace QuantityTracker.Desktop.ViewModels;

public sealed record SimDeviceRow(SimulatedDevice Device, string? LogicalId, string? Operator)
{
    public string Label => $"{LogicalId ?? "(unregistered)"} – {Operator ?? "no operator"} – {Device.Label}";
    public string State => Device.IsConnected ? "Connected" : "Unplugged";
    public override string ToString() => Label;
}

/// <summary>Drives virtual numpads through the real pipeline, mapping and database.</summary>
public sealed partial class SimulationViewModel : PageViewModel
{
    private readonly SimulationService _sim;
    private readonly IDeviceMappingService _mapping;
    private readonly InputPipeline _pipeline;
    private readonly ISettingsService _settings;
    private readonly ITradeService _trades;

    public SimulationViewModel(SimulationService sim, IDeviceMappingService mapping, InputPipeline pipeline, ISettingsService settings, AppEvents events, ITradeService trades)
    {
        _sim = sim;
        _trades = trades;
        _mapping = mapping;
        _pipeline = pipeline;
        _settings = settings;
        events.DevicesChanged += () => Ui.Post(Rebuild);
    }

    public override string Title => "Simulation";
    public override string Icon => "\uE768";

    public ObservableCollection<SimDeviceRow> Devices { get; } = [];

    [ObservableProperty] private SimDeviceRow? _selected;
    [ObservableProperty] private string _quantity = "25";
    [ObservableProperty] private int _burstRounds = 10;
    [ObservableProperty] private string? _burstResult;
    [ObservableProperty] private bool _burstPassed;
    [ObservableProperty] private int _moveHub = 3;
    [ObservableProperty] private int _movePort = 1;
    [ObservableProperty] private string _replacementSerial = "SN-NEW-001";

    public override Task OnNavigatedToAsync()
    {
        Rebuild();
        return Task.CompletedTask;
    }

    private void Rebuild()
    {
        var keep = Selected?.Device.SimId;
        var states = _mapping.GetRegisteredStates();
        Devices.Clear();
        foreach (var d in _sim.Source.Devices)
        {
            var loc = SimulatedKeyboardSource.LocationPath(d.Hub, d.Port);
            var reg = states.FirstOrDefault(s => string.Equals(s.Device.UsbLocationPath, loc, StringComparison.OrdinalIgnoreCase))?.Device;
            Devices.Add(new SimDeviceRow(d, reg?.LogicalDeviceId, reg?.AssignedOperator?.Name));
        }
        Selected = Devices.FirstOrDefault(d => d.Device.SimId == keep) ?? Devices.FirstOrDefault();
    }

    private SimulatedDevice? Dev()
    {
        if (Selected is null) Ui.Info("Select a virtual numpad first (or create the 15 virtual numpads).");
        return Selected?.Device;
    }

    [RelayCommand]
    private Task Seed() => RunAsync(async () =>
    {
        await _sim.SeedAsync(15);
        Rebuild();
    }, "15 virtual numpads, operators and mappings are ready");

    [RelayCommand]
    private void AddDevice()
    {
        var used = _sim.Source.Devices.Select(d => (d.Hub, d.Port)).ToHashSet();
        var port = 1;
        while (used.Contains((4, port))) port++;
        _sim.Source.AddDevice(4, port);
        StatusMessage = $"Unregistered virtual numpad plugged into Hub 4 / Port {port}. Register it in Device Configuration.";
    }

    [RelayCommand]
    private void Key(string key)
    {
        if (Dev() is not { } d) return;
        switch (key)
        {
            case "Enter": _sim.Source.Enter(d); break;
            case "Back": _sim.Source.Press(d, KeyClassifier.SC_BACKSPACE); break;
            case "Clear": _sim.Source.Press(d, KeyClassifier.SC_ESC); break;
            case ".": _sim.Source.Press(d, KeyClassifier.SC_NPDECIMAL); break;
            case "-": _sim.Source.Press(d, KeyClassifier.SC_NPMINUS); break;
            default: _sim.Source.Press(d, SimulatedKeyboardSource.DigitScanCode(key[0])); break;
        }
    }

    [RelayCommand]
    private void TypeAndEnter()
    {
        if (Dev() is not { } d) return;
        _sim.Source.Type(d, Quantity.Replace("\n", "") + "\n");
    }

    [RelayCommand]
    private void HoldKey()
    {
        if (Dev() is not { } d) return;
        _sim.Source.Hold(d, SimulatedKeyboardSource.DigitScanCode('7'), repeats: 12);
        StatusMessage = "Held '7' with 12 autorepeat events – the buffer should contain a single 7.";
    }

    [RelayCommand]
    private void Disconnect()
    {
        if (Dev() is { } d) _sim.Source.Disconnect(d);
        Rebuild();
    }

    [RelayCommand]
    private void Reconnect()
    {
        if (Dev() is { } d) _sim.Source.Connect(d);
        Rebuild();
    }

    [RelayCommand]
    private void Move()
    {
        if (Dev() is not { } d) return;
        if (_sim.Source.Devices.Any(x => x != d && x.IsConnected && x.Hub == MoveHub && x.Port == MovePort))
        {
            Ui.Warn($"Hub {MoveHub} / Port {MovePort} is occupied by another virtual numpad.");
            return;
        }
        _sim.Source.MoveToPort(d, MoveHub, MovePort);
        StatusMessage = $"Moved to Hub {MoveHub} / Port {MovePort}. A port-bound registration now needs confirmation in Device Configuration.";
        Rebuild();
    }

    [RelayCommand]
    private void Replace()
    {
        if (Dev() is not { } d) return;
        _sim.Source.ReplaceUnit(d, string.IsNullOrWhiteSpace(ReplacementSerial) ? null : ReplacementSerial.Trim());
        StatusMessage = "A different unit (same model) was plugged into the same port.";
        Rebuild();
    }

    [RelayCommand]
    private Task Burst() => RunAsync(async () =>
    {
        if (await _trades.GetRunningAsync() is null)
        {
            BurstResult = "Not run – no trade is running, so every entry would be discarded. Create and start a trade on the Trades page first.";
            BurstPassed = false;
            return;
        }
        BurstResult = "Running…";
        var max = Math.Min(_settings.Current.MaxQuantity, 999);
        var r = await Task.Run(() => _sim.RunConcurrentBurstAsync(Math.Clamp(BurstRounds, 1, 500), max));
        BurstPassed = r.Passed;
        BurstResult = (r.Passed ? "PASSED" : "FAILED") +
                      $" – {r.Entries} entries typed concurrently; expected quantity {r.ExpectedQuantity:N0}, recorded {r.RecordedQuantityDelta:N0} in {r.RecordedEntriesDelta} records." +
                      (r.Mismatches.Count == 0 ? "" : "\n" + string.Join("\n", r.Mismatches));
    });

    [RelayCommand]
    private Task Drain() => RunAsync(() => _pipeline.DrainAsync());
}
