using System.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;
using QuantityTracker.Infrastructure;
using QuantityTracker.Infrastructure.Services;

namespace QuantityTracker.Desktop.ViewModels;

public sealed record ReportTypeOption(ReportType Type, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class ReportsViewModel : PageViewModel
{
    private readonly IReportingService _reports;
    private readonly IOperatorService _operators;
    private readonly IDeviceRepository _devices;
    private readonly ISettingsService _settings;
    private readonly CsvExporter _csv;
    private readonly AppPaths _paths;
    private readonly RuntimeContext _context;
    private readonly ITradeService _trades;
    private ReportResult? _last;
    private ReportRequest? _lastRequest;
    private bool _loaded;

    public ReportsViewModel(IReportingService reports, IOperatorService operators, IDeviceRepository devices, ISettingsService settings,
        CsvExporter csv, AppPaths paths, RuntimeContext context, ITradeService trades)
    {
        _trades = trades;
        _reports = reports;
        _operators = operators;
        _devices = devices;
        _settings = settings;
        _csv = csv;
        _paths = paths;
        _context = context;
        Filter = new FilterBarViewModel(showStatus: false, showSearch: false, showTrade: true) { FromDate = DateTime.Today, ToDate = DateTime.Today };
        _selectedType = Types[0];
    }

    public override string Title => "Reports";
    public override string Icon => "\uE9D2";

    public FilterBarViewModel Filter { get; }
    public IReadOnlyList<ReportTypeOption> Types { get; } =
    [
        new(ReportType.OperatorWise, "Operator-wise quantity"),
        new(ReportType.TradeWise, "Trade-wise (one row per trade, with fields)"),
        new(ReportType.DeviceWise, "Device-wise"),
        new(ReportType.RoomWise, "Room-wise"),
        new(ReportType.DateWise, "Date-wise"),
        new(ReportType.PendingVsProcessed, "Pending / accepted / rejected"),
        new(ReportType.DailySummary, "Daily summary (date × operator)"),
    ];

    [ObservableProperty] private ReportTypeOption _selectedType;
    [ObservableProperty] private DataView? _result;
    [ObservableProperty] private string? _reportTitle;
    [ObservableProperty] private string? _notes;

    /// <summary>Set by the Trades page: open the operator-wise report of this trade.</summary>
    public int? PendingTradeId { get; set; }

    public override async Task OnNavigatedToAsync()
    {
        if (!_loaded)
        {
            await Filter.LoadOptionsAsync(_operators, _devices);
            _loaded = true;
        }
        await Filter.LoadTradesAsync(_trades);
        if (PendingTradeId is int trade)
        {
            PendingTradeId = null;
            Filter.SelectTrade(trade);
            SelectedType = Types.First(t => t.Type == ReportType.OperatorWise);
            await GenerateCommand.ExecuteAsync(null);
        }
    }

    [RelayCommand]
    private void QuickRange(string range)
    {
        var today = DateTime.Today;
        (Filter.FromDate, Filter.ToDate) = range switch
        {
            "yesterday" => (today.AddDays(-1), today.AddDays(-1)),
            "week" => (today.AddDays(-6), today),
            "month" => (new DateTime(today.Year, today.Month, 1), today),
            _ => (today, today),
        };
    }

    [RelayCommand]
    private Task Generate() => RunAsync(async () =>
    {
        var from = DateOnly.FromDateTime(Filter.FromDate ?? DateTime.Today);
        var to = DateOnly.FromDateTime(Filter.ToDate ?? Filter.FromDate ?? DateTime.Today);
        var request = new ReportRequest(SelectedType.Type, from, to, Filter.SelectedOperator?.Id, Filter.SelectedDevice?.Id, Filter.Room, Filter.TradeId, Filter.WithoutTrade);
        var report = await _reports.GenerateAsync(request);

        var table = new DataTable();
        // DataGrid auto-generated column bindings break on '/', '.', '[' and ']' in names (CSV keeps the originals).
        foreach (var c in report.Columns) table.Columns.Add(c.Replace("/", "-").Replace(".", "").Replace("[", "(").Replace("]", ")"), typeof(object));
        foreach (var r in report.Rows) table.Rows.Add(r);
        Result = table.DefaultView;
        ReportTitle = (_context.IsSimulation ? "[SIMULATION] " : "") + report.Title;
        Notes = report.Notes;
        _last = report;
        _lastRequest = request;
    });

    [RelayCommand]
    private Task Export() => RunAsync(async () =>
    {
        if (_last is null || _lastRequest is null)
        {
            Ui.Info("Generate a report first.");
            return;
        }
        var dir = _settings.Current.CsvExportDirectory ?? _paths.ExportDir;
        var path = await _csv.WriteReportAsync(dir, _lastRequest, _last, _context.IsSimulation);
        StatusMessage = "Exported to " + path;
        Ui.SelectFile(path);
    });

    [RelayCommand]
    private void OpenExportFolder() => Ui.OpenFolder(_settings.Current.CsvExportDirectory ?? _paths.ExportDir);
}
