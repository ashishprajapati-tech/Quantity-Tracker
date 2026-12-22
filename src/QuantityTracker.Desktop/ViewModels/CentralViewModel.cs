using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Desktop.Services;
using QuantityTracker.Infrastructure.Central;
using QuantityTracker.StationSync;

namespace QuantityTracker.Desktop.ViewModels;

/// <summary>
/// Multi-site (QTC-CR-003): registers this PC as a station of its room with a one-time code from an admin, and shows the
/// link to the central server: Online or Offline, entries waiting to sync, clock difference (US03, US08).
/// </summary>
public sealed partial class CentralViewModel : PageViewModel
{
    private readonly CentralSyncService _sync;
    private readonly EarlierEntriesImporter _importer;

    public CentralViewModel(CentralSyncService sync, EarlierEntriesImporter importer)
    {
        _sync = sync;
        _importer = importer;
        _sync.StatusChanged += s => Ui.Post(() => Apply(s));
        Refresh();
        Apply(_sync.Status);
    }

    public override string Title => "Multi-site";
    public override string Icon => "\uE774"; // globe

    [ObservableProperty] private string _serverUrl = "https://";
    [ObservableProperty] private string _code = "";
    [ObservableProperty] private string _pcName = Environment.MachineName;
    [ObservableProperty] private bool _isRegistered;
    [ObservableProperty] private string _registrationText = "";
    [ObservableProperty] private bool _online;
    [ObservableProperty] private int _waiting;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string? _problem;
    [ObservableProperty] private string? _clockText;
    [ObservableProperty] private bool _clockAlert;

    [ObservableProperty] private string _importText = "";

    public override async Task OnNavigatedToAsync()
    {
        if (!IsRegistered) return;
        try
        {
            var n = await _importer.CountAsync();
            ImportText = n == 0
                ? "No earlier entries on this PC to send."
                : $"{n:N0} entries were recorded on this PC before it became a station. Send them once so the region's reports include them.";
        }
        catch (Exception e)
        {
            ImportText = $"Could not count earlier entries: {e.Message}";
        }
    }

    [RelayCommand]
    private Task ImportEarlier() => RunAsync(async () =>
    {
        var progress = new Progress<(int Done, int Total)>(p => ImportText = $"Sending… {p.Done:N0} of {p.Total:N0}");
        var r = await _importer.ImportAsync(progress);
        ImportText = $"Done: {r.Added:N0} sent, {r.AlreadyHad:N0} the server already had. Entries on this PC are unchanged.";
    });

    /// <summary>Short text for the top bar; empty when this PC is not a station.</summary>
    public string BarText => !IsRegistered ? "" : Online ? $"Central: online · {Waiting:N0} waiting" : $"Central: OFFLINE · {Waiting:N0} waiting";

    [RelayCommand]
    private Task Register() => RunAsync(async () =>
    {
        var reg = await _sync.RegisterAsync(ServerUrl, Code, PcName);
        Code = "";
        Refresh();
        Ui.Info($"This PC is now station #{reg.StationId} of room {reg.RoomName}.\n\nEntries typed here are saved on this PC first and sent to the central server.");
    }, "Registered.");

    [RelayCommand]
    private Task Forget() => RunAsync(async () =>
    {
        if (!Ui.Confirm("Stop sending this PC's entries to the central server?\n\nEntries already waiting stay on this PC. Ask an admin to revoke the PC on the server as well."))
            return;
        await _sync.ForgetAsync();
        Refresh();
    });

    private void Refresh()
    {
        var reg = _sync.Registration;
        IsRegistered = reg is not null;
        if (reg is not null)
        {
            ServerUrl = reg.ServerUrl;
            RegistrationText = $"Station #{reg.StationId} · room {reg.RoomName} · {reg.ServerUrl} · registered {reg.RegisteredAtUtc.ToLocalTime():dd MMM yyyy HH:mm}";
        }
        else
        {
            RegistrationText = "This PC works on its own. Register it to send its entries to the central server.";
        }
        OnPropertyChanged(nameof(BarText));
    }

    private void Apply(SyncStatus s)
    {
        Online = s.Online;
        Waiting = s.Waiting;
        Problem = s.Problem;
        StatusText = s.Online
            ? $"Online · {s.Waiting:N0} entries waiting to sync"
            : $"Offline · {s.Waiting:N0} entries waiting. Recording continues; they are sent when the line returns.";
        ClockText = s.ClockSkewMs is { } ms ? $"Clock difference from the server: {ms / 1000:+0.000;-0.000} s" : null;
        ClockAlert = s.ClockAlert;
        OnPropertyChanged(nameof(BarText));
    }
}
