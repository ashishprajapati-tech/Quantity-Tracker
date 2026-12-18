using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Core.Devices;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;
using QuantityTracker.Infrastructure;

namespace QuantityTracker.Desktop.ViewModels;

public sealed record InterfaceRow(HardwareIdentity Id, MatchDecision? Decision, string? MappedTo)
{
    public string Handle => $"0x{(long)Id.DeviceHandle:X}";
    public string RawName => Id.RawInputDeviceName;
    public string? Interface => Id.InterfaceInstanceId;
    public string? UsbInstance => Id.UsbDeviceInstanceId;
    public string VidPid => Id.VidPid;
    public string? Serial => Id.SerialNumber;
    public string? LocationPath => Id.UsbLocationPath;
    public string? LocationInfo => Id.UsbLocationInfo;
    public string? Hub => Id.ParentHubInstanceId;
    public string? Keys => Id.KeyCount?.ToString();
    public string Outcome => Decision?.Outcome.ToString() ?? "—";
    public string? Mapped => MappedTo;
    public string? Reason => Decision?.Reason;
    public string? Error => Id.ResolutionError;
}

public sealed record EventRow(string Time, string Device, string Type, string? Details);

public sealed partial class DiagnosticsViewModel : PageViewModel
{
    private readonly IDeviceMappingService _mapping;
    private readonly IDeviceRepository _devices;
    private readonly InputPipeline _pipeline;
    private readonly AppPaths _paths;

    public DiagnosticsViewModel(IDeviceMappingService mapping, IDeviceRepository devices, InputPipeline pipeline, AppPaths paths, AppEvents events)
    {
        _mapping = mapping;
        _devices = devices;
        _pipeline = pipeline;
        _paths = paths;
        events.RawKey += o =>
        {
            if (IsPaused) return;
            var e = o.Event;
            var line = $"{e.TimestampUtc.ToLocalTime():HH:mm:ss.fff}  h=0x{(long)e.DeviceHandle:X}  {(e.IsKeyUp ? "up  " : "down")}  scan=0x{e.MakeCode:X2}{(e.IsE0 ? " E0" : "   ")}  vk=0x{e.VirtualKey:X2}  {o.Outcome}";
            Ui.Post(() =>
            {
                RawLog.Insert(0, line);
                while (RawLog.Count > 300) RawLog.RemoveAt(RawLog.Count - 1);
            });
        };
        events.DevicesChanged += () => Ui.Post(RebuildInterfaces);
    }

    public override string Title => "Diagnostics";
    public override string Icon => "\uE9D9";

    public ObservableCollection<InterfaceRow> Interfaces { get; } = [];
    public ObservableCollection<string> RawLog { get; } = [];
    public ObservableCollection<EventRow> Events { get; } = [];

    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string _sourceInfo = "";

    public string CaptureNotes =>
        "Raw Input is registered for Generic Desktop/Keyboard with RIDEV_INPUTSINK | RIDEV_DEVNOTIFY on a hidden window owned by a dedicated thread. " +
        "It observes keystrokes from every keyboard while the app is in the background; it does not block them (RIDEV_NOLEGACY is not used), " +
        "so numpad keystrokes also reach whichever application has focus. Input is not delivered while the secure desktop (UAC prompt, lock screen) " +
        "is active, and may not be delivered while an elevated (administrator) window is in the foreground if this app is not elevated (UIPI). " +
        "Injected input (SendInput / on-screen keyboard) has no device handle and is ignored.";

    public override Task OnNavigatedToAsync()
    {
        RebuildInterfaces();
        return RunAsync(LoadEventsAsync);
    }

    private void RebuildInterfaces()
    {
        var decisions = _mapping.GetPhysicalDevices();
        var states = _mapping.GetRegisteredStates();
        Interfaces.Clear();
        foreach (var i in _mapping.GetInterfaces().OrderBy(i => i.UsbLocationPath ?? i.RawInputDeviceName))
        {
            var d = decisions.FirstOrDefault(x => x.Device.PhysicalKey == i.PhysicalKey);
            var mapped = d?.DeviceId is int id ? states.FirstOrDefault(s => s.Device.Id == id)?.Device.LogicalDeviceId : null;
            Interfaces.Add(new InterfaceRow(i, d, mapped));
        }
        var src = _pipeline.Source;
        SourceInfo = $"Source: {src.Description} · running: {(src.IsRunning ? "yes" : "NO")} · pipeline: {(_pipeline.IsRunning ? "running" : "STOPPED")}" +
                     (src.LastError is null ? "" : $" · last error: {src.LastError}") +
                     $" · {Interfaces.Count} keyboard interface(s), {decisions.Count} physical device(s)";
    }

    private async Task LoadEventsAsync()
    {
        var events = await _devices.GetRecentEventsAsync(300);
        var names = _mapping.GetRegisteredStates().ToDictionary(s => s.Device.Id, s => s.Device.LogicalDeviceId);
        Events.Clear();
        foreach (var e in events)
            Events.Add(new EventRow(e.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                e.DeviceId is int id ? names.GetValueOrDefault(id, $"#{id}") : "—", e.EventType.ToString(), e.Details));
    }

    [RelayCommand]
    private Task Refresh() => RunAsync(async () =>
    {
        _pipeline.RequestReconcile();
        await Task.Delay(500);
        RebuildInterfaces();
        await LoadEventsAsync();
    });

    [RelayCommand]
    private void ClearLog() => RawLog.Clear();

    [RelayCommand]
    private void OpenLogs() => Ui.OpenFolder(_paths.LogDir);

    [RelayCommand]
    private void CopyInterfaces()
    {
        var text = string.Join(Environment.NewLine, Interfaces.Select(i =>
            $"{i.Handle}\t{i.VidPid}\t{i.Serial}\t{i.LocationPath}\t{i.LocationInfo}\t{i.UsbInstance}\t{i.Interface}\t{i.RawName}\t{i.Outcome}\t{i.Mapped}\t{i.Reason}\t{i.Error}"));
        System.Windows.Clipboard.SetText(text);
        StatusMessage = "Copied to clipboard";
    }
}
