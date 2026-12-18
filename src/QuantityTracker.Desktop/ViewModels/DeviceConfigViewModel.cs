using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Core.Devices;
using QuantityTracker.Core.Input;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;

namespace QuantityTracker.Desktop.ViewModels;

public sealed record RegisteredRow(RegisteredDeviceState State)
{
    public int Id => State.Device.Id;
    public string LogicalId => State.Device.LogicalDeviceId;
    public string Operator => State.Device.AssignedOperator?.Name ?? "(none)";
    public string Location => State.Device.Location ?? State.Device.AssignedOperator?.Location ?? "—";
    public string HubPort => State.Device.HubPortLabel;
    public string Binding => State.Device.BindingMode switch { BindingMode.UsbPort => "USB port", BindingMode.DeviceSerial => "Serial", _ => "PnP instance" };
    public ConnectionStatus Status => State.Status;
    public string StatusText => State.Status == ConnectionStatus.NeedsConfirmation ? "Needs confirmation" : State.Status.ToString();
    public string? Reason => State.Reason;
    public string VidPid => State.Device.VendorId is null ? "—" : $"{State.Device.VendorId}:{State.Device.ProductId}";
    public string Serial => State.Device.SerialNumber ?? "—";
    public string? LocationPath => State.Device.UsbLocationPath;
}

public sealed record PhysicalRow(MatchDecision Decision, string? MappedTo, string? CandidateLabel)
{
    public string PhysicalKey => Decision.Device.PhysicalKey;
    public HardwareIdentity Primary => Decision.Device.Primary;
    public string Description => Primary.Description ?? "Keyboard device";
    public string VidPid => Primary.VidPid;
    public string Serial => Primary.SerialNumber ?? "—";
    public string Location => Primary.UsbLocationPath ?? "(not available)";
    public string LocationInfo => Primary.UsbLocationInfo ?? "—";
    public string Keys => Primary.KeyCount?.ToString() ?? "?";
    public string Interfaces => Decision.Device.Interfaces.Count.ToString();
    public MatchOutcome Outcome => Decision.Outcome;
    public string OutcomeText => Decision.Outcome switch
    {
        MatchOutcome.Matched => $"Mapped → {MappedTo}",
        MatchOutcome.NeedsConfirmation => $"Needs confirmation ({CandidateLabel})",
        MatchOutcome.Conflict => "Conflict",
        _ => "Not registered",
    };
    public string Reason => Decision.Reason;
    public bool IsLikelyNumpad => Primary.KeyCount is > 0 and <= 40;
    public bool CanConfirm => Decision.Outcome == MatchOutcome.NeedsConfirmation && Decision.CandidateDeviceId is not null;
}

public sealed record BindingOption(BindingMode Mode, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Admin: scan, identify by keypress, register, edit, test, confirm and remove numpad mappings.</summary>
public sealed partial class DeviceConfigViewModel : PageViewModel
{
    private static readonly Option NoOperator = new(null, "(no operator)");
    private readonly IDeviceMappingService _mapping;
    private readonly InputPipeline _pipeline;
    private readonly IOperatorService _operators;
    private IDisposable? _capture;
    private string? _testPhysicalKey;

    public DeviceConfigViewModel(IDeviceMappingService mapping, InputPipeline pipeline, IOperatorService operators, AppEvents events)
    {
        _mapping = mapping;
        _pipeline = pipeline;
        _operators = operators;
        events.DevicesChanged += () => Ui.Post(Rebuild);
        events.DataChanged += w => { if (w == "operators") Ui.Post(() => _ = LoadOperatorsAsync()); };
    }

    public override string Title => "Device Configuration";
    public override string Icon => "\uE765";

    public ObservableCollection<RegisteredRow> Registered { get; } = [];
    public ObservableCollection<PhysicalRow> Physical { get; } = [];
    public ObservableCollection<Option> OperatorOptions { get; } = [];
    public ObservableCollection<string> TestLog { get; } = [];
    public IReadOnlyList<BindingOption> BindingOptions { get; } =
    [
        new(BindingMode.UsbPort, "USB port (physical location)"),
        new(BindingMode.DeviceSerial, "Device serial number (follows the numpad)"),
        new(BindingMode.PnpInstance, "PnP instance ID (fallback)"),
    ];

    [ObservableProperty] private RegisteredRow? _selectedRegistered;
    [ObservableProperty] private PhysicalRow? _selectedPhysical;
    [ObservableProperty] private string? _capturePrompt;
    [ObservableProperty] private bool _isCapturing;
    [ObservableProperty] private bool _isTesting;
    [ObservableProperty] private string? _testTitle;
    [ObservableProperty] private string? _conflictSummary;

    // Registration form
    [ObservableProperty] private bool _isFormVisible;
    [ObservableProperty] private string _formTitle = "";
    [ObservableProperty] private int? _editingDeviceId;
    [ObservableProperty] private string? _formPhysicalKey;
    [ObservableProperty] private string _formLogicalId = "";
    [ObservableProperty] private string? _formFriendlyName;
    [ObservableProperty] private Option? _formOperator;
    [ObservableProperty] private string? _formLocation;
    [ObservableProperty] private string? _formHub;
    [ObservableProperty] private string? _formPort;
    [ObservableProperty] private BindingOption? _formBinding;
    [ObservableProperty] private string? _formIdentity;

    partial void OnFormOperatorChanged(Option? value)
    {
        if (value?.Id is null || !string.IsNullOrWhiteSpace(FormLocation)) return;
        _ = Task.Run(async () =>
        {
            var ops = await _operators.GetOperatorsAsync();
            var loc = ops.FirstOrDefault(o => o.Operator.Id == value.Id)?.Operator.Location;
            Ui.Post(() => { if (string.IsNullOrWhiteSpace(FormLocation)) FormLocation = loc; });
        });
    }

    public override async Task OnNavigatedToAsync()
    {
        await LoadOperatorsAsync();
        Rebuild();
    }

    private async Task LoadOperatorsAsync()
    {
        var ops = await _operators.GetOperatorsAsync(includeInactive: false);
        var keep = FormOperator?.Id;
        OperatorOptions.Clear();
        OperatorOptions.Add(NoOperator);
        foreach (var o in ops)
            OperatorOptions.Add(new Option(o.Operator.Id, o.DeviceLogicalId is null ? $"{o.Operator.Name} ({o.Operator.EmployeeCode})" : $"{o.Operator.Name} ({o.Operator.EmployeeCode}) – now on {o.DeviceLogicalId}"));
        FormOperator = OperatorOptions.FirstOrDefault(o => o.Id == keep) ?? NoOperator;
    }

    private void Rebuild()
    {
        var states = _mapping.GetRegisteredStates();
        var selReg = SelectedRegistered?.Id;
        var selPhys = SelectedPhysical?.PhysicalKey;
        Registered.Clear();
        foreach (var s in states) Registered.Add(new RegisteredRow(s));

        string? Label(int? id) => id is null ? null : states.FirstOrDefault(s => s.Device.Id == id)?.Device.LogicalDeviceId;
        Physical.Clear();
        foreach (var d in _mapping.GetPhysicalDevices().OrderBy(d => d.Outcome == MatchOutcome.Matched).ThenBy(d => d.Device.Primary.UsbLocationPath))
            Physical.Add(new PhysicalRow(d, Label(d.DeviceId), Label(d.CandidateDeviceId)));

        SelectedRegistered = Registered.FirstOrDefault(r => r.Id == selReg);
        SelectedPhysical = Physical.FirstOrDefault(p => p.PhysicalKey == selPhys);

        var problems = Registered.Where(r => r.Status is ConnectionStatus.Conflict or ConnectionStatus.NeedsConfirmation)
            .Select(r => $"{r.LogicalId}: {r.Reason}").ToList();
        ConflictSummary = problems.Count == 0 ? null : string.Join(Environment.NewLine, problems);
    }

    [RelayCommand]
    private void Scan()
    {
        _pipeline.RequestReconcile();
        StatusMessage = "Rescanning connected keyboards…";
        _ = Task.Delay(600).ContinueWith(_ => Ui.Post(() =>
        {
            Rebuild();
            StatusMessage = $"{Physical.Count} keyboard device(s) connected, {Physical.Count(p => p.Outcome == MatchOutcome.Unregistered)} not registered";
        }));
    }

    // ---------------- Identify by keypress

    [RelayCommand]
    private void AddNumpad() => StartIdentify(rebindDeviceId: null);

    [RelayCommand]
    private void RebindByKeypress()
    {
        if (SelectedRegistered is null)
        {
            Ui.Info("Select the registration to re-bind first.");
            return;
        }
        StartIdentify(SelectedRegistered.Id);
    }

    private void StartIdentify(int? rebindDeviceId)
    {
        StopCapture();
        IsFormVisible = false;
        IsCapturing = true;
        var label = rebindDeviceId is null ? null : Registered.FirstOrDefault(r => r.Id == rebindDeviceId)?.LogicalId;
        CapturePrompt = label is null
            ? "Press any key on the numpad you want to register…"
            : $"Press any key on the numpad that should become {label}…";

        var done = 0;
        _capture = _pipeline.BeginCapture(k =>
        {
            if (k.Event.IsKeyUp) return true;           // swallow while identifying
            if (k.Route.Identity is null) return true;  // injected / unknown input
            if (Interlocked.Exchange(ref done, 1) == 1) return true;
            var key = k.Route.Identity.PhysicalKey;
            Ui.Post(() => OnIdentified(key, rebindDeviceId));
            return true;
        });
    }

    private void OnIdentified(string physicalKey, int? rebindDeviceId)
    {
        StopCapture();
        Rebuild();
        var row = Physical.FirstOrDefault(p => p.PhysicalKey == physicalKey);
        if (row is null)
        {
            Ui.Warn("The device that sent the key press could not be resolved. Check Diagnostics.");
            return;
        }
        SelectedPhysical = row;

        if (rebindDeviceId is int id)
        {
            var target = Registered.FirstOrDefault(r => r.Id == id);
            if (Ui.Confirm($"Bind {target?.LogicalId} to this device?\n\n{Describe(row.Primary)}"))
                _ = RunAsync(() => _mapping.RebindAsync(id, physicalKey), $"{target?.LogicalId} re-bound");
            return;
        }

        if (row.Outcome == MatchOutcome.Matched)
        {
            var reg = Registered.FirstOrDefault(r => r.LogicalId == row.MappedTo);
            Ui.Info($"This numpad is already registered as {row.MappedTo}. Opening it for editing.");
            if (reg is not null) OpenEdit(reg);
            return;
        }
        OpenNewForm(row);
    }

    [RelayCommand]
    private void RegisterSelectedPhysical()
    {
        if (SelectedPhysical is null)
        {
            Ui.Info("Select a connected device in the list, or use \"Add numpad\" and press a key on it.");
            return;
        }
        if (SelectedPhysical.Outcome == MatchOutcome.Matched)
        {
            Ui.Info($"That device is already registered as {SelectedPhysical.MappedTo}.");
            return;
        }
        OpenNewForm(SelectedPhysical);
    }

    private void OpenNewForm(PhysicalRow row)
    {
        var (hub, port) = TopologyLabels.Suggest(row.Primary);
        var used = Registered.Select(r => r.LogicalId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var n = 1;
        while (used.Contains($"USB-{n:00}")) n++;

        EditingDeviceId = null;
        FormPhysicalKey = row.PhysicalKey;
        FormTitle = "Register numpad";
        FormLogicalId = $"USB-{n:00}";
        FormFriendlyName = row.Primary.Description;
        FormOperator = NoOperator;
        FormLocation = null;
        FormHub = hub;
        FormPort = port;
        FormBinding = BindingOptions.First(b => b.Mode == DeviceMatcher.DefaultBinding(row.Primary));
        FormIdentity = Describe(row.Primary);
        IsFormVisible = true;
        if (row.Primary.KeyCount is > 40)
            StatusMessage = $"Note: this device reports {row.Primary.KeyCount} keys – it looks like a full keyboard, not a numpad.";
    }

    [RelayCommand]
    private void EditSelected()
    {
        if (SelectedRegistered is null) return;
        OpenEdit(SelectedRegistered);
    }

    private void OpenEdit(RegisteredRow r)
    {
        var d = r.State.Device;
        EditingDeviceId = d.Id;
        FormPhysicalKey = null;
        FormTitle = $"Edit {d.LogicalDeviceId}";
        FormLogicalId = d.LogicalDeviceId;
        FormFriendlyName = d.FriendlyName;
        FormOperator = OperatorOptions.FirstOrDefault(o => o.Id == d.AssignedOperatorId)
                       ?? (d.AssignedOperator is null ? NoOperator : new Option(d.AssignedOperatorId, d.AssignedOperator.Name));
        FormLocation = d.Location;
        FormHub = d.HubLabel;
        FormPort = d.PortLabel;
        FormBinding = BindingOptions.First(b => b.Mode == d.BindingMode);
        FormIdentity = $"Status: {r.StatusText}{(r.Reason is null ? "" : " – " + r.Reason)}\n" +
                       $"VID:PID {r.VidPid}   Serial {r.Serial}\n" +
                       $"USB location path: {d.UsbLocationPath ?? "n/a"}\nLocation info: {d.UsbLocationInfo ?? "n/a"}\n" +
                       $"USB instance: {d.UsbDeviceInstanceId ?? "n/a"}\nHID interface: {d.PnpInstanceId ?? "n/a"}";
        IsFormVisible = true;
    }

    [RelayCommand]
    private Task SaveForm() => RunAsync(async () =>
    {
        var request = new DeviceRegistrationRequest(FormLogicalId, FormFriendlyName, FormOperator?.Id, FormLocation, FormHub, FormPort, FormBinding?.Mode);
        if (FormOperator?.Label.Contains("– now on") == true &&
            !Ui.Confirm($"{FormOperator.Label}.\n\nMove this operator to {FormLogicalId}? Their previous numpad will be unassigned; past entries keep their attribution."))
            return;

        if (EditingDeviceId is int id) await _mapping.UpdateRegistrationAsync(id, request);
        else if (FormPhysicalKey is not null) await _mapping.RegisterAsync(FormPhysicalKey, request);
        IsFormVisible = false;
        await LoadOperatorsAsync();
        Rebuild();
    }, "Mapping saved");

    [RelayCommand]
    private void CancelForm() => IsFormVisible = false;

    [RelayCommand]
    private Task RemoveSelected() => RunAsync(async () =>
    {
        if (SelectedRegistered is null) return;
        if (!Ui.Confirm($"Remove the mapping {SelectedRegistered.LogicalId}?\n\nThe numpad will stop recording entries. All submitted records and their history are kept."))
            return;
        await _mapping.RetireAsync(SelectedRegistered.Id);
        IsFormVisible = false;
    }, "Mapping removed");

    [RelayCommand]
    private Task ConfirmSelected() => RunAsync(async () =>
    {
        var p = SelectedPhysical;
        if (p is null || !p.CanConfirm)
        {
            Ui.Info("Select a connected device whose status is \"Needs confirmation\".");
            return;
        }
        if (!Ui.Confirm($"Confirm that this device is {p.CandidateLabel}?\n\n{p.Reason}\n\n{Describe(p.Primary)}\n\nEntries from it will be recorded for {p.CandidateLabel}'s operator."))
            return;
        await _mapping.RebindAsync(p.Decision.CandidateDeviceId!.Value, p.PhysicalKey);
    }, "Mapping confirmed");

    // ---------------- Test

    [RelayCommand]
    private void TestSelected()
    {
        if (SelectedRegistered is null) return;
        var key = SelectedRegistered.State.PhysicalKey;
        if (SelectedRegistered.Status != ConnectionStatus.Connected || key is null)
        {
            Ui.Info($"{SelectedRegistered.LogicalId} is not connected.");
            return;
        }
        StopCapture();
        TestLog.Clear();
        _testPhysicalKey = key;
        IsTesting = true;
        TestTitle = $"Testing {SelectedRegistered.LogicalId} – key presses are shown here and NOT recorded. Other numpads keep working.";
        _capture = _pipeline.BeginCapture(k =>
        {
            if (!string.Equals(k.Route.Identity?.PhysicalKey, _testPhysicalKey, StringComparison.OrdinalIgnoreCase)) return false;
            if (!k.Event.IsKeyUp)
            {
                var c = KeyClassifier.Classify(k.Event.MakeCode, k.Event.IsE0, k.Event.VirtualKey);
                var text = c.Kind switch
                {
                    KeyKind.Digit => c.Char.ToString(),
                    KeyKind.Enter => "ENTER",
                    KeyKind.Backspace => "BACKSPACE",
                    KeyKind.Clear => "CLEAR",
                    KeyKind.Invalid => $"'{c.Char}' (invalid)",
                    _ => "ignored",
                };
                var line = $"{DateTime.Now:HH:mm:ss.fff}  {text,-14} scan=0x{k.Event.MakeCode:X2}{(k.Event.IsE0 ? " E0" : "")} vk=0x{k.Event.VirtualKey:X2}";
                Ui.Post(() =>
                {
                    TestLog.Insert(0, line);
                    while (TestLog.Count > 50) TestLog.RemoveAt(TestLog.Count - 1);
                });
            }
            return true;
        });
    }

    [RelayCommand]
    private void StopCapture()
    {
        _capture?.Dispose();
        _capture = null;
        IsCapturing = false;
        IsTesting = false;
        CapturePrompt = null;
        _testPhysicalKey = null;
    }

    private static string Describe(HardwareIdentity p) =>
        $"{p.Description ?? "Keyboard device"} ({p.Manufacturer ?? "unknown manufacturer"})\n" +
        $"VID:PID {p.VidPid}   Serial {p.SerialNumber ?? "not available"}   Keys {p.KeyCount?.ToString() ?? "?"}\n" +
        $"USB location path: {p.UsbLocationPath ?? "not available"}\nLocation info: {p.UsbLocationInfo ?? "n/a"}\n" +
        $"USB instance: {p.UsbDeviceInstanceId ?? "n/a"}\nHID interface: {p.InterfaceInstanceId ?? "n/a"}" +
        (p.ResolutionError is null ? "" : $"\nNote: {p.ResolutionError}");
}
