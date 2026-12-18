using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;
using Serilog;

namespace QuantityTracker.Desktop.ViewModels;

public sealed partial class DashboardViewModel : PageViewModel
{
    private readonly ISubmissionRepository _submissions;
    private readonly ISubmissionService _service;
    private readonly IOperatorService _operators;
    private readonly IDeviceRepository _devices;
    private readonly IDeviceMappingService _mapping;
    private readonly RuntimeContext _context;
    private readonly DispatcherTimer _kpiTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _loaded;

    public DashboardViewModel(ISubmissionRepository submissions, ISubmissionService service, IOperatorService operators, IDeviceRepository devices,
        IDeviceMappingService mapping, AppEvents events, RuntimeContext context)
    {
        _submissions = submissions;
        _service = service;
        _operators = operators;
        _devices = devices;
        _mapping = mapping;
        _context = context;
        Filter = new FilterBarViewModel(showStatus: false, showSearch: true);
        Filter.Changed += () => _ = ReloadQueueAsync();

        _kpiTimer.Tick += async (_, _) =>
        {
            _kpiTimer.Stop();
            await RefreshKpisAsync();
        };

        events.SubmissionCreated += s => Ui.Post(() => OnSubmissionCreated(s));
        events.SubmissionProcessed += id => Ui.Post(() =>
        {
            var row = Queue.FirstOrDefault(r => r.Id == id);
            if (row is not null) Queue.Remove(row);
            ScheduleKpis();
        });
        events.DevicesChanged += () => Ui.Post(UpdateDeviceCounts);
        events.Notice += n => Ui.Post(() =>
        {
            Activity.Insert(0, new NoticeRow(n.TimestampUtc.ToLocalTime(), n.Severity, n.Message));
            while (Activity.Count > 100) Activity.RemoveAt(Activity.Count - 1);
            if (n.Severity == NoticeSeverity.Error) Sounds.Problem();
        });
        events.DataChanged += area => Ui.Post(() => _ = Filter.LoadOptionsAsync(_operators, _devices));
    }

    public override string Title => "Dashboard";
    public override string Icon => "\uE80F";

    public FilterBarViewModel Filter { get; }
    public ObservableCollection<SubmissionRowViewModel> Queue { get; } = [];
    public ObservableCollection<NoticeRow> Activity { get; } = [];
    public IReadOnlyList<string> KpiScopes { get; } = ["Today", "All time"];

    [ObservableProperty] private string _kpiScope = "Today";
    [ObservableProperty] private int _connectedDevices;
    [ObservableProperty] private int _registeredDevices;
    [ObservableProperty] private int _pendingCount;
    [ObservableProperty] private long _pendingQuantity;
    [ObservableProperty] private int _submittedCount;
    [ObservableProperty] private long _submittedQuantity;
    [ObservableProperty] private int _processedCount;
    [ObservableProperty] private long _processedQuantity;
    [ObservableProperty] private string _queueCaption = "";

    partial void OnKpiScopeChanged(string value) => ScheduleKpis();

    public override async Task OnNavigatedToAsync()
    {
        if (!_loaded)
        {
            await Filter.LoadOptionsAsync(_operators, _devices);
            _loaded = true;
        }
        UpdateDeviceCounts();
        await ReloadQueueAsync();
        await RefreshKpisAsync();
    }

    private void OnSubmissionCreated(Submission s)
    {
        Sounds.Submitted();
        ScheduleKpis();
        if (!_loaded || !Filter.Matches(s) || Queue.Any(r => r.Id == s.Id)) return;
        var row = new SubmissionRowViewModel(s) { IsNew = true };
        Queue.Insert(0, row);
        QueueCaption = $"{Queue.Count} pending in view";
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            row.IsNew = false;
        };
        t.Start();
    }

    private async Task ReloadQueueAsync()
    {
        try
        {
            var rows = await _submissions.QueryAsync(Filter.ToQuery(SubmissionStatus.Pending, take: 2000));
            Queue.Clear();
            foreach (var s in rows) Queue.Add(new SubmissionRowViewModel(s));
            QueueCaption = rows.Count >= 2000 ? "Showing the latest 2,000 pending entries" : $"{rows.Count} pending in view";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Loading pending queue failed");
            StatusMessage = "Could not load the queue: " + ex.Message;
        }
    }

    private void ScheduleKpis()
    {
        _kpiTimer.Stop();
        _kpiTimer.Start();
    }

    private async Task RefreshKpisAsync()
    {
        try
        {
            DateTime? from = null, to = null;
            if (KpiScope == "Today")
            {
                from = DateTime.Today.ToUniversalTime();
                to = DateTime.Today.AddDays(1).ToUniversalTime();
            }
            var t = await _submissions.GetTotalsAsync(from, to);
            PendingCount = t.PendingCount;
            PendingQuantity = t.PendingQuantity;
            SubmittedCount = t.SubmittedCount;
            SubmittedQuantity = t.SubmittedQuantity;
            ProcessedCount = t.ProcessedCount;
            ProcessedQuantity = t.ProcessedQuantity;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "KPI refresh failed");
        }
    }

    private void UpdateDeviceCounts()
    {
        var states = _mapping.GetRegisteredStates();
        RegisteredDevices = states.Count;
        ConnectedDevices = states.Count(s => s.Status == ConnectionStatus.Connected);
    }

    [RelayCommand]
    private async Task MarkDone(SubmissionRowViewModel? row)
    {
        if (row is null || row.IsBusy) return;
        row.IsBusy = true;
        try
        {
            if (!await _service.MarkDoneAsync(row.Id))
            {
                Queue.Remove(row); // already processed elsewhere
                ScheduleKpis();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Marking submission {Id} done failed", row.Id);
            Ui.Error($"Could not mark entry #{row.Id} as Done. It remains pending.\n\n{ex.Message}");
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    [RelayCommand]
    private Task Refresh() => OnNavigatedToAsync();

    [RelayCommand]
    private void ClearActivity() => Activity.Clear();
}
