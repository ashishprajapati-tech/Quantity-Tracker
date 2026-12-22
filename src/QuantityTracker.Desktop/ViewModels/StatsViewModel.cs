using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;
using Serilog;

namespace QuantityTracker.Desktop.ViewModels;

/// <summary>Today's figures, numpad connections and the full activity log (moved off the Live trade screen).</summary>
public sealed partial class StatsViewModel : PageViewModel
{
    private readonly ISubmissionRepository _submissions;
    private readonly ITradeService _trades;
    private readonly IDeviceMappingService _mapping;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(400) };

    public StatsViewModel(ISubmissionRepository submissions, ITradeService trades, IDeviceMappingService mapping, AppEvents events)
    {
        _submissions = submissions;
        _trades = trades;
        _mapping = mapping;
        _refresh.Tick += async (_, _) =>
        {
            _refresh.Stop();
            await LoadAsync();
        };
        events.SubmissionCreated += _ => Ui.Post(Schedule);
        trades.Changed += _ => Ui.Post(Schedule);
        events.DevicesChanged += () => Ui.Post(UpdateDevices);
        events.Notice += n => Ui.Post(() =>
        {
            Activity.Insert(0, new NoticeRow(n.TimestampUtc.ToLocalTime(), n.Severity, n.Message));
            while (Activity.Count > 200) Activity.RemoveAt(Activity.Count - 1);
        });
    }

    public override string Title => "Stats";
    public override string Icon => "\uE9D9";

    public ObservableCollection<NoticeRow> Activity { get; } = [];

    [ObservableProperty] private int _connectedDevices;
    [ObservableProperty] private int _registeredDevices;
    [ObservableProperty] private int _tradesToday;
    [ObservableProperty] private int _entriesToday;
    [ObservableProperty] private long _quantityToday;
    [ObservableProperty] private long _averagePerTrade;
    [ObservableProperty] private string _openTrade = "";
    [ObservableProperty] private long _openQuantity;

    public override async Task OnNavigatedToAsync()
    {
        await LoadAsync();
    }

    private void Schedule()
    {
        _refresh.Stop();
        _refresh.Start();
    }

    private async Task LoadAsync()
    {
        try
        {
            UpdateDevices();
            var today = DateTime.Today;
            var totals = await _submissions.GetTotalsAsync(today.ToUniversalTime(), today.AddDays(1).ToUniversalTime());
            EntriesToday = totals.SubmittedCount;
            QuantityToday = totals.SubmittedQuantity;

            var d = DateOnly.FromDateTime(today);
            var trades = await _trades.QueryAsync(new TradeQuery { From = d, To = d });
            var submitted = trades.Where(t => t.Trade.Status == TradeStatus.Submitted).ToList();
            TradesToday = submitted.Count;
            AveragePerTrade = submitted.Count == 0 ? 0 : submitted.Sum(t => t.Totals.Quantity) / submitted.Count;

            var open = await _trades.GetOpenAsync();
            OpenTrade = open.Label;
            OpenQuantity = (await _trades.GetTotalsAsync(open.Id)).Quantity;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Stats refresh failed");
            StatusMessage = "Could not load the figures: " + ex.Message;
        }
    }

    private void UpdateDevices()
    {
        var states = _mapping.GetRegisteredStates();
        RegisteredDevices = states.Count;
        ConnectedDevices = states.Count(s => s.Status == ConnectionStatus.Connected);
    }

    [RelayCommand]
    private Task Refresh() => LoadAsync();

    [RelayCommand]
    private void ClearActivity() => Activity.Clear();
}
