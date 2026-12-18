using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Core.Input;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;
using Serilog;

namespace QuantityTracker.Desktop.ViewModels;

public sealed partial class DeviceCardViewModel(int id) : ObservableObject
{
    public int Id { get; } = id;
    [ObservableProperty] private string _logicalId = "";
    [ObservableProperty] private string _operatorName = "";
    [ObservableProperty] private string _location = "";
    [ObservableProperty] private string _hubPort = "";
    [ObservableProperty] private ConnectionStatus _status;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string? _statusReason;
    [ObservableProperty] private string _lastInput = "—";
    [ObservableProperty] private string _buffer = "";
    [ObservableProperty] private bool _isSaving;
    [ObservableProperty] private int _unsavedCount;
    [ObservableProperty] private string? _message;
    [ObservableProperty] private int _todayCount;
    [ObservableProperty] private long _todayQuantity;
    [ObservableProperty] private bool _hasProblem;

    public void ApplyBuffer(BufferSnapshot b)
    {
        HasProblem = b.UnsavedCount > 0 || (b.LastMessage is { } m && !m.StartsWith("Saved", StringComparison.Ordinal));
        Buffer = b.Text;
        IsSaving = b.IsSaving;
        UnsavedCount = b.UnsavedCount;
        Message = b.UnsavedCount > 0 ? $"{b.UnsavedCount} entr{(b.UnsavedCount == 1 ? "y" : "ies")} NOT yet saved – retrying" : b.LastMessage;
        if (b.LastKeyUtc is { } t) LastInput = t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    }
}

/// <summary>Live grid of every registered numpad, including disconnected ones.</summary>
public sealed partial class DevicesViewModel : PageViewModel
{
    private readonly IDeviceMappingService _mapping;
    private readonly ISubmissionRepository _submissions;
    private readonly IInputBufferManager _buffers;
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };

    public DevicesViewModel(IDeviceMappingService mapping, ISubmissionRepository submissions, IInputBufferManager buffers, AppEvents events)
    {
        _mapping = mapping;
        _submissions = submissions;
        _buffers = buffers;
        _statsTimer.Tick += async (_, _) =>
        {
            _statsTimer.Stop();
            await RefreshStatsAsync();
        };
        events.DevicesChanged += () => Ui.Post(RebuildCards);
        events.BufferChanged += b => Ui.Post(() => Cards.FirstOrDefault(c => c.Id == b.DeviceId)?.ApplyBuffer(b));
        events.SubmissionCreated += _ => Ui.Post(() =>
        {
            _statsTimer.Stop();
            _statsTimer.Start();
        });
    }

    public override string Title => "Device Monitor";
    public override string Icon => "\uE7F4";

    public ObservableCollection<DeviceCardViewModel> Cards { get; } = [];
    [ObservableProperty] private string _summary = "";

    public override async Task OnNavigatedToAsync()
    {
        RebuildCards();
        await RefreshStatsAsync();
    }

    private void RebuildCards()
    {
        var states = _mapping.GetRegisteredStates();
        foreach (var gone in Cards.Where(c => states.All(s => s.Device.Id != c.Id)).ToList()) Cards.Remove(gone);
        var index = 0;
        foreach (var s in states)
        {
            var card = Cards.FirstOrDefault(c => c.Id == s.Device.Id);
            if (card is null)
            {
                card = new DeviceCardViewModel(s.Device.Id);
                Cards.Insert(index, card);
                card.ApplyBuffer(_buffers.GetSnapshot(s.Device.Id));
                if (card.LastInput == "—" && s.Device.LastSeenAt is { } seen) card.LastInput = seen.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            }
            var d = s.Device;
            card.LogicalId = d.LogicalDeviceId;
            card.OperatorName = d.AssignedOperator?.Name ?? "(no operator)";
            card.Location = d.Location ?? d.AssignedOperator?.Location ?? "—";
            card.HubPort = d.HubPortLabel;
            card.Status = s.Status;
            card.StatusText = s.Status switch
            {
                ConnectionStatus.NeedsConfirmation => "Needs confirmation",
                ConnectionStatus.Unknown => "Unknown",
                _ => s.Status.ToString(),
            };
            card.StatusReason = s.Status == ConnectionStatus.Connected ? null : s.Reason;
            index++;
        }
        Summary = $"{states.Count(s => s.Status == ConnectionStatus.Connected)} of {states.Count} registered numpads connected";
    }

    private async Task RefreshStatsAsync()
    {
        try
        {
            var stats = await _submissions.GetDeviceStatsAsync(DateTime.Today.ToUniversalTime(), DateTime.Today.AddDays(1).ToUniversalTime());
            foreach (var c in Cards)
            {
                var st = stats.FirstOrDefault(s => s.DeviceId == c.Id);
                c.TodayCount = st?.Count ?? 0;
                c.TodayQuantity = st?.Quantity ?? 0;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Device stats refresh failed");
        }
    }

    [RelayCommand]
    private Task Refresh() => OnNavigatedToAsync();
}
