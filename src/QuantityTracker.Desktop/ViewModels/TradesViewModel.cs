using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;
using QuantityTracker.Infrastructure;
using QuantityTracker.Infrastructure.Services;

namespace QuantityTracker.Desktop.ViewModels;

/// <summary>
/// Trade report: every trade with its open and submit times (to the microsecond), who submitted it and its totals, filtered by
/// date, name, operator, numpad and submitter. Selecting a trade lists its entries. Both lists export to CSV.
/// </summary>
public sealed partial class TradesViewModel : PageViewModel
{
    private const int MaxTrades = 2000;
    private static readonly Option AllOperators = new(null, "All operators");
    private static readonly Option AllDevices = new(null, "All numpads");
    private const string Everyone = "Everyone";

    private readonly ITradeService _trades;
    private readonly ISubmissionRepository _submissions;
    private readonly IOperatorService _operators;
    private readonly IDeviceRepository _devices;
    private readonly ISettingsService _settings;
    private readonly CsvExporter _csv;
    private readonly AppPaths _paths;
    private readonly RuntimeContext _context;
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private bool _suspend;

    public TradesViewModel(ITradeService trades, ISubmissionRepository submissions, IOperatorService operators, IDeviceRepository devices,
        ISettingsService settings, CsvExporter csv, AppPaths paths, RuntimeContext context)
    {
        _trades = trades;
        _submissions = submissions;
        _operators = operators;
        _devices = devices;
        _settings = settings;
        _csv = csv;
        _paths = paths;
        _context = context;
        _fromDate = DateTime.Today;
        _toDate = DateTime.Today;
        _selectedOperator = AllOperators;
        _selectedDevice = AllDevices;
        _selectedSubmitter = Everyone;
        OperatorOptions.Add(AllOperators);
        DeviceOptions.Add(AllDevices);
        Submitters.Add(Everyone);
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            _ = RunAsync(ReloadAsync);
        };
        trades.Changed += _ => Ui.Post(Schedule);
    }

    public override string Title => "Trade report";
    public override string Icon => "\uE8F1";

    public ObservableCollection<TradeRowViewModel> Trades { get; } = [];
    public ObservableCollection<TradeEntryRow> Entries { get; } = [];
    public ObservableCollection<Option> OperatorOptions { get; } = [];
    public ObservableCollection<Option> DeviceOptions { get; } = [];
    public ObservableCollection<string> Submitters { get; } = [];

    [ObservableProperty] private DateTime? _fromDate;
    [ObservableProperty] private DateTime? _toDate;
    [ObservableProperty] private string _nameFilter = "";
    [ObservableProperty] private Option? _selectedOperator;
    [ObservableProperty] private Option? _selectedDevice;
    [ObservableProperty] private string? _selectedSubmitter;
    [ObservableProperty] private TradeRowViewModel? _selectedTrade;
    [ObservableProperty] private string _caption = "";
    [ObservableProperty] private string _entriesTitle = "Entries";
    [ObservableProperty] private string _entriesCaption = "";

    partial void OnFromDateChanged(DateTime? value) => Schedule();
    partial void OnToDateChanged(DateTime? value) => Schedule();
    partial void OnNameFilterChanged(string value) => Schedule();
    partial void OnSelectedOperatorChanged(Option? value) => Schedule();
    partial void OnSelectedDeviceChanged(Option? value) => Schedule();
    partial void OnSelectedSubmitterChanged(string? value) => Schedule();
    partial void OnSelectedTradeChanged(TradeRowViewModel? value) => _ = RunAsync(LoadEntriesAsync);

    private void Schedule()
    {
        if (_suspend) return;
        _debounce.Stop();
        _debounce.Start();
    }

    public override async Task OnNavigatedToAsync()
    {
        await RunAsync(async () =>
        {
            await LoadOptionsAsync();
            await ReloadAsync();
        });
    }

    private async Task LoadOptionsAsync()
    {
        var ops = await _operators.GetOperatorsAsync();
        var devs = await _devices.GetAllAsync(includeRetired: true);
        var people = await _trades.GetSubmittersAsync();
        _suspend = true;
        try
        {
            var op = SelectedOperator?.Id;
            var dev = SelectedDevice?.Id;
            var who = SelectedSubmitter;
            OperatorOptions.Clear();
            OperatorOptions.Add(AllOperators);
            foreach (var o in ops.OrderBy(o => o.Operator.Name, StringComparer.CurrentCultureIgnoreCase))
                OperatorOptions.Add(new Option(o.Operator.Id, o.Operator.IsActive ? o.Operator.Name : o.Operator.Name + " (inactive)"));
            DeviceOptions.Clear();
            DeviceOptions.Add(AllDevices);
            foreach (var d in devs.OrderBy(d => d.LogicalDeviceId)) DeviceOptions.Add(new Option(d.Id, d.IsRetired ? d.LogicalDeviceId + " (removed)" : d.LogicalDeviceId));
            Submitters.Clear();
            Submitters.Add(Everyone);
            foreach (var p in people) Submitters.Add(p);
            SelectedOperator = OperatorOptions.FirstOrDefault(o => o.Id == op) ?? AllOperators;
            SelectedDevice = DeviceOptions.FirstOrDefault(o => o.Id == dev) ?? AllDevices;
            SelectedSubmitter = Submitters.Contains(who ?? "") ? who : Everyone;
        }
        finally
        {
            _suspend = false;
        }
    }

    private TradeQuery Query() => new()
    {
        From = FromDate is { } f ? DateOnly.FromDateTime(f) : null,
        To = ToDate is { } t ? DateOnly.FromDateTime(t) : null,
        Name = string.IsNullOrWhiteSpace(NameFilter) ? null : NameFilter.Trim(),
        OperatorId = SelectedOperator?.Id,
        DeviceId = SelectedDevice?.Id,
        SubmittedBy = SelectedSubmitter is null or Everyone ? null : SelectedSubmitter,
        Take = MaxTrades,
    };

    private async Task ReloadAsync()
    {
        var keep = SelectedTrade?.Id;
        var list = await _trades.QueryAsync(Query());
        Trades.Clear();
        foreach (var t in list) Trades.Add(new TradeRowViewModel(t));
        var narrowed = SelectedOperator?.Id is not null || SelectedDevice?.Id is not null;
        Caption = $"{list.Count:N0} trade{(list.Count == 1 ? "" : "s")}{(list.Count >= MaxTrades ? $" (the latest {MaxTrades:N0})" : "")} · " +
                  $"{list.Sum(t => t.Totals.Entries):N0} entries · quantity {list.Sum(t => t.Totals.Quantity):N0}" +
                  (narrowed ? " (only the chosen operator / numpad)" : "");
        SelectedTrade = Trades.FirstOrDefault(t => t.Id == keep) ?? Trades.FirstOrDefault();
        if (SelectedTrade is null) await LoadEntriesAsync();
    }

    private async Task LoadEntriesAsync()
    {
        Entries.Clear();
        if (SelectedTrade is not { } t)
        {
            EntriesTitle = "Entries";
            EntriesCaption = "";
            return;
        }
        var rows = await _submissions.QueryAsync(new SubmissionQuery
        {
            TradeId = t.Id, OperatorId = SelectedOperator?.Id, DeviceId = SelectedDevice?.Id, Take = 100_000,
        });
        foreach (var s in rows.OrderBy(s => s.FcfsSequence)) Entries.Add(new TradeEntryRow(s));
        EntriesTitle = $"{t.Name} · entries";
        EntriesCaption = $"{Entries.Count:N0} entries · quantity {Entries.Sum(e => (long)e.Quantity):N0}";
    }

    [RelayCommand]
    private void QuickRange(string range)
    {
        var today = DateTime.Today;
        _suspend = true;
        (FromDate, ToDate) = range switch
        {
            "yesterday" => (today.AddDays(-1), today.AddDays(-1)),
            "week" => (today.AddDays(-6), today),
            "month" => (new DateTime(today.Year, today.Month, 1), today),
            _ => (today, today),
        };
        _suspend = false;
        Schedule();
    }

    [RelayCommand]
    private void ClearFilters()
    {
        _suspend = true;
        FromDate = null;
        ToDate = null;
        NameFilter = "";
        SelectedOperator = AllOperators;
        SelectedDevice = AllDevices;
        SelectedSubmitter = Everyone;
        _suspend = false;
        Schedule();
    }

    [RelayCommand]
    private Task Refresh() => RunAsync(async () =>
    {
        await LoadOptionsAsync();
        await ReloadAsync();
    });

    private string ExportDir => _settings.Current.CsvExportDirectory ?? _paths.ExportDir;

    [RelayCommand]
    private Task ExportTrades() => RunAsync(async () =>
    {
        var list = await _trades.QueryAsync(Query());
        var path = await _csv.WriteTradesAsync(ExportDir, list, _context.IsSimulation);
        StatusMessage = $"Exported {list.Count:N0} trades to {path}";
        Ui.SelectFile(path);
    });

    [RelayCommand]
    private Task ExportEntries() => RunAsync(async () =>
    {
        var list = await _trades.QueryAsync(Query());
        if (list.Count == 0)
        {
            Ui.Info("No trades match the filters.");
            return;
        }
        var names = list.ToDictionary(t => t.Trade.Id, t => t.Trade.Name);
        var rows = await _submissions.QueryAsync(new SubmissionQuery
        {
            TradeIds = names.Keys.ToList(), OperatorId = SelectedOperator?.Id, DeviceId = SelectedDevice?.Id, Take = 1_000_000,
        });
        var path = await _csv.WriteSubmissionsAsync(ExportDir, rows.OrderBy(s => s.FcfsSequence), _context.IsSimulation, names);
        StatusMessage = $"Exported {rows.Count:N0} entries of {list.Count:N0} trades to {path}";
        Ui.SelectFile(path);
    });

    [RelayCommand]
    private void OpenExportFolder() => Ui.OpenFolder(ExportDir);
}

public sealed class TradeRowViewModel(TradeSummary summary)
{
    public Trade Trade { get; } = summary.Trade;
    public TradeTotals Totals { get; } = summary.Totals;
    public int Id => Trade.Id;
    public string Name => Trade.Name;
    public bool IsOpen => Trade.Status == TradeStatus.Open;
    public string State => TradeOption.State(Trade.Status);
    public string OpenedAt => CsvExporter.LocalPrecise(Trade.OpenedAtUtc);
    public string SubmittedAt => Trade.SubmittedAtUtc is { } s ? CsvExporter.LocalPrecise(s) : "open";
    public string SubmittedBy => Trade.SubmittedBy ?? "";
}

public sealed class TradeEntryRow(Submission s)
{
    public long Sequence { get; } = s.FcfsSequence;
    public string Time { get; } = CsvExporter.LocalPrecise(s.SubmittedAtUtc);
    public string Operator { get; } = s.OperatorNameSnapshot;
    public string Device { get; } = s.LogicalDeviceIdSnapshot;
    public int Quantity { get; } = s.Quantity;
}
