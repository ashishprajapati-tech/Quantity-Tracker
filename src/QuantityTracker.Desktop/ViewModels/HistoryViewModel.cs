using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;
using QuantityTracker.Infrastructure;
using QuantityTracker.Infrastructure.Services;

namespace QuantityTracker.Desktop.ViewModels;

/// <summary>All submissions (Pending and Done) with filters, paging and CSV export.</summary>
public sealed partial class HistoryViewModel : PageViewModel
{
    private const int PageSize = 500;
    private readonly ISubmissionRepository _submissions;
    private readonly ISubmissionService _service;
    private readonly IOperatorService _operators;
    private readonly IDeviceRepository _devices;
    private readonly ISettingsService _settings;
    private readonly CsvExporter _csv;
    private readonly AppPaths _paths;
    private readonly RuntimeContext _context;
    private bool _loaded;

    public HistoryViewModel(ISubmissionRepository submissions, ISubmissionService service, IOperatorService operators, IDeviceRepository devices,
        ISettingsService settings, CsvExporter csv, AppPaths paths, RuntimeContext context, AppEvents events)
    {
        _submissions = submissions;
        _service = service;
        _operators = operators;
        _devices = devices;
        _settings = settings;
        _csv = csv;
        _paths = paths;
        _context = context;
        Filter = new FilterBarViewModel(showStatus: true, showSearch: true);
        Filter.Changed += () => _ = RunAsync(ReloadAsync);
        events.SubmissionProcessed += id => Ui.Post(() => Rows.FirstOrDefault(r => r.Id == id)?.MarkDoneLocally(_context.UserName));
    }

    public override string Title => "History";
    public override string Icon => "\uE81C";

    public FilterBarViewModel Filter { get; }
    public ObservableCollection<SubmissionRowViewModel> Rows { get; } = [];
    public int? PendingOperatorFilter { get; set; }

    [ObservableProperty] private bool _canLoadMore;
    [ObservableProperty] private string _caption = "";

    public override async Task OnNavigatedToAsync()
    {
        if (!_loaded)
        {
            await Filter.LoadOptionsAsync(_operators, _devices);
            _loaded = true;
        }
        if (PendingOperatorFilter is int op)
        {
            await Filter.LoadOptionsAsync(_operators, _devices);
            Filter.SelectOperator(op);
            PendingOperatorFilter = null;
        }
        await RunAsync(ReloadAsync);
    }

    private async Task ReloadAsync()
    {
        var rows = await _submissions.QueryAsync(Filter.ToQuery(take: PageSize));
        Rows.Clear();
        foreach (var s in rows) Rows.Add(new SubmissionRowViewModel(s));
        CanLoadMore = rows.Count == PageSize;
        UpdateCaption();
    }

    private void UpdateCaption() =>
        Caption = $"{Rows.Count:N0} entries shown · quantity {Rows.Sum(r => (long)r.Quantity):N0} (pending {Rows.Where(r => r.IsPending).Sum(r => (long)r.Quantity):N0}, done {Rows.Where(r => !r.IsPending).Sum(r => (long)r.Quantity):N0})";

    [RelayCommand]
    private Task LoadMore() => RunAsync(async () =>
    {
        var last = Rows.LastOrDefault()?.Id;
        var rows = await _submissions.QueryAsync(Filter.ToQuery(take: PageSize) with { BeforeId = last });
        foreach (var s in rows) Rows.Add(new SubmissionRowViewModel(s));
        CanLoadMore = rows.Count == PageSize;
        UpdateCaption();
    });

    [RelayCommand]
    private Task Refresh() => RunAsync(ReloadAsync);

    [RelayCommand]
    private Task Export() => RunAsync(async () =>
    {
        var all = await _submissions.QueryAsync(Filter.ToQuery(take: 1_000_000));
        var dir = _settings.Current.CsvExportDirectory ?? _paths.ExportDir;
        var path = await _csv.WriteSubmissionsAsync(dir, all, _context.IsSimulation);
        StatusMessage = $"Exported {all.Count:N0} rows to {path}";
        Ui.SelectFile(path);
    });

    [RelayCommand]
    private async Task MarkDone(SubmissionRowViewModel? row)
    {
        if (row is null || !row.IsPending || row.IsBusy) return;
        row.IsBusy = true;
        await RunAsync(async () =>
        {
            await _service.MarkDoneAsync(row.Id);
            row.MarkDoneLocally(_context.UserName);
            UpdateCaption();
        });
        row.IsBusy = false;
    }
}
