using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;
using Serilog;

namespace QuantityTracker.Desktop.ViewModels;

/// <summary>
/// Live queue of one trade (the running trade by default), its totals, and Accept / Reject of single, selected or all
/// pending entries. Numpad entries are recorded only while a trade is running.
/// </summary>
public sealed partial class DashboardViewModel : PageViewModel
{
    private const int QueueLimit = 2000;
    private readonly ISubmissionRepository _submissions;
    private readonly ISubmissionService _service;
    private readonly IOperatorService _operators;
    private readonly IDeviceRepository _devices;
    private readonly IDeviceMappingService _mapping;
    private readonly ITradeService _trades;
    private readonly ISettingsService _settings;
    private readonly RuntimeContext _context;
    private readonly DispatcherTimer _kpiTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private IReadOnlyList<TradeSummary> _tradeList = [];
    private bool _loaded;
    private bool _suspendTradeChange;
    private bool _queueCapped;

    public DashboardViewModel(ISubmissionRepository submissions, ISubmissionService service, IOperatorService operators, IDeviceRepository devices,
        IDeviceMappingService mapping, ITradeService trades, ISettingsService settings, AppEvents events, RuntimeContext context)
    {
        _context = context;
        _submissions = submissions;
        _service = service;
        _operators = operators;
        _devices = devices;
        _mapping = mapping;
        _trades = trades;
        _settings = settings;
        Filter = new FilterBarViewModel(showStatus: false, showSearch: true);
        Filter.Changed += () => _ = ReloadQueueAsync();
        _rejectEnabled = settings.Current.RejectEnabled;

        _kpiTimer.Tick += async (_, _) =>
        {
            _kpiTimer.Stop();
            await RefreshKpisAsync();
        };

        events.SubmissionCreated += s => Ui.Post(() => OnSubmissionCreated(s));
        events.SubmissionsProcessed += (ids, _) => Ui.Post(() =>
        {
            var set = ids.ToHashSet();
            for (var i = Queue.Count - 1; i >= 0; i--)
                if (set.Contains(Queue[i].Id)) Queue.RemoveAt(i);
            UpdateSelection();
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
        trades.Changed += t => Ui.Post(() => _ = LoadTradesAsync());
        settings.Changed += s => Ui.Post(() => RejectEnabled = s.RejectEnabled);
    }

    public override string Title => "Dashboard";
    public override string Icon => "\uE80F";

    public FilterBarViewModel Filter { get; }
    public ObservableCollection<SubmissionRowViewModel> Queue { get; } = [];
    public ObservableCollection<NoticeRow> Activity { get; } = [];
    public ObservableCollection<Option> TradeOptions { get; } = [];

    [ObservableProperty] private Option? _selectedTradeOption;
    [ObservableProperty] private string _tradeState = "";
    [ObservableProperty] private string _tradeInfo = "";
    [ObservableProperty] private bool _canStartTrade;
    [ObservableProperty] private bool _canEndTrade;
    [ObservableProperty] private bool _isTradeRunning;
    [ObservableProperty] private string _runningTradeText = "";
    [ObservableProperty] private bool _rejectEnabled;

    [ObservableProperty] private int _connectedDevices;
    [ObservableProperty] private int _registeredDevices;
    [ObservableProperty] private int _entries;
    [ObservableProperty] private long _quantity;
    [ObservableProperty] private int _pendingCount;
    [ObservableProperty] private long _pendingQuantity;
    [ObservableProperty] private int _acceptedCount;
    [ObservableProperty] private long _acceptedQuantity;
    [ObservableProperty] private int _rejectedCount;
    [ObservableProperty] private long _rejectedQuantity;
    [ObservableProperty] private string _queueCaption = "";
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private bool _allSelected;

    /// <summary>Selected trade id; null = entries recorded before trades existed.</summary>
    private int? SelectedTradeId => SelectedTradeOption?.Id is int id && id > 0 ? id : null;
    private TradeSummary? SelectedTrade => SelectedTradeId is int id ? _tradeList.FirstOrDefault(t => t.Trade.Id == id) : null;
    public bool HasQueue => Queue.Count > 0;

    partial void OnSelectedTradeOptionChanged(Option? value)
    {
        UpdateTradeState();
        if (_suspendTradeChange || !_loaded) return;
        _ = ReloadQueueAsync();
        ScheduleKpis();
    }

    public override async Task OnNavigatedToAsync()
    {
        if (!_loaded)
        {
            await Filter.LoadOptionsAsync(_operators, _devices);
            _loaded = true;
        }
        RejectEnabled = _settings.Current.RejectEnabled;
        UpdateDeviceCounts();
        await LoadTradesAsync();
        await ReloadQueueAsync();
        await RefreshKpisAsync();
    }

    // ------------------------------------------------------------------ trades

    private int? _lastRunningId;

    private async Task LoadTradesAsync()
    {
        try
        {
            _tradeList = await _trades.GetAllAsync();
            var keep = SelectedTradeOption?.Id;
            var running = _tradeList.FirstOrDefault(t => t.Trade.Status == TradeStatus.Running)?.Trade;
            _suspendTradeChange = true;
            TradeOptions.Clear();
            foreach (var t in _tradeList) TradeOptions.Add(new Option(t.Trade.Id, TradeOption.Label(t.Trade)));
            TradeOptions.Add(FilterBarViewModel.NoTrade);
            // A newly started trade is shown at once; otherwise the admin's choice is kept.
            var newlyStarted = running is not null && running.Id != _lastRunningId;
            _lastRunningId = running?.Id;
            var next = (newlyStarted ? null : TradeOptions.FirstOrDefault(o => o.Id == keep && keep is not null))
                       ?? (running is not null ? TradeOptions.First(o => o.Id == running.Id) : TradeOptions[0]);
            var changed = next.Id != keep;
            SelectedTradeOption = next;
            _suspendTradeChange = false;

            IsTradeRunning = running is not null;
            RunningTradeText = running is null
                ? "No trade is running. Numpad entries are discarded until a trade is started (Trades page or Start trade above)."
                : $"Running: {running.Label} · started {running.StartedAtUtc?.ToLocalTime():HH:mm}";
            UpdateTradeState();
            if (changed && _loaded)
            {
                await ReloadQueueAsync();
                ScheduleKpis();
            }
        }
        catch (Exception ex)
        {
            _suspendTradeChange = false;
            Log.Error(ex, "Loading trades failed");
        }
    }

    private void UpdateTradeState()
    {
        var t = SelectedTrade?.Trade;
        var anotherRunning = _tradeList.Any(x => x.Trade.Status == TradeStatus.Running);
        TradeState = t is null ? "Before trades" : TradeOption.State(t.Status);
        TradeInfo = t is null ? "Entries recorded before trades were introduced."
            : string.Join(" · ", new[]
            {
                t.StartedAtUtc is { } s ? $"started {s.ToLocalTime():yyyy-MM-dd HH:mm}" : "not started yet",
                t.ClosedAtUtc is { } c ? $"ended {c.ToLocalTime():yyyy-MM-dd HH:mm}" : null,
                TradeFields.Summary(t.Fields),
            }.Where(x => !string.IsNullOrEmpty(x)));
        CanStartTrade = t is { Status: TradeStatus.Draft } && !anotherRunning;
        CanEndTrade = t is { Status: TradeStatus.Running };
    }

    [RelayCommand]
    private Task StartTrade() => RunAsync(async () =>
    {
        if (SelectedTrade?.Trade is not { } t) return;
        if (!Ui.Confirm($"Start trade {t.Label}?\n\nFrom now on every numpad entry is recorded under this trade.")) return;
        await _trades.StartAsync(t.Id, _context.UserName);
    });

    [RelayCommand]
    private Task EndTrade() => RunAsync(async () =>
    {
        if (SelectedTrade is not { } t) return;
        var pending = t.Totals.PendingCount;
        if (!Ui.Confirm($"End trade {t.Trade.Label}?\n\nNumpad entries are discarded until another trade is started." +
                        (pending > 0 ? $"\n{pending:N0} entries are still pending; they can still be accepted after the trade has ended." : ""))) return;
        await _trades.CloseAsync(t.Trade.Id, _context.UserName);
    });

    // ------------------------------------------------------------------ queue

    private void OnSubmissionCreated(Submission s)
    {
        Sounds.Submitted();
        ScheduleKpis();
        if (!_loaded || s.TradeId != SelectedTradeId || !Filter.Matches(s) || Queue.Any(r => r.Id == s.Id)) return;
        var row = NewRow(s);
        row.IsNew = true;
        Queue.Insert(0, row);
        UpdateCaption();
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            row.IsNew = false;
        };
        t.Start();
    }

    private SubmissionRowViewModel NewRow(Submission s)
    {
        var row = new SubmissionRowViewModel(s);
        row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SubmissionRowViewModel.IsSelected)) UpdateSelection(); };
        return row;
    }

    private async Task ReloadQueueAsync()
    {
        try
        {
            var query = Filter.ToQuery(SubmissionStatus.Pending, take: QueueLimit) with { TradeId = SelectedTradeId, WithoutTrade = SelectedTradeId is null };
            var rows = await _submissions.QueryAsync(query);
            Queue.Clear();
            foreach (var s in rows) Queue.Add(NewRow(s));
            _queueCapped = rows.Count >= QueueLimit;
            UpdateCaption();
            UpdateSelection();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Loading pending queue failed");
            StatusMessage = "Could not load the queue: " + ex.Message;
        }
    }

    private void UpdateCaption()
    {
        QueueCaption = _queueCapped
            ? $"Showing the latest {QueueLimit:N0} pending entries"
            : $"{Queue.Count:N0} pending in view · qty {Queue.Sum(r => (long)r.Quantity):N0}";
        OnPropertyChanged(nameof(HasQueue));
    }

    private bool _updatingSelection;

    private void UpdateSelection()
    {
        if (_updatingSelection) return;
        SelectedCount = Queue.Count(r => r.IsSelected);
        _updatingSelection = true;
        AllSelected = Queue.Count > 0 && SelectedCount == Queue.Count;
        _updatingSelection = false;
        UpdateCaption();
    }

    partial void OnAllSelectedChanged(bool value)
    {
        if (_updatingSelection) return;
        _updatingSelection = true;
        foreach (var r in Queue) r.IsSelected = value;
        _updatingSelection = false;
        SelectedCount = value ? Queue.Count : 0;
    }

    // ------------------------------------------------------------------ accept / reject

    [RelayCommand]
    private Task Accept(SubmissionRowViewModel? row) => ProcessRow(row, SubmissionStatus.Done);

    [RelayCommand]
    private Task Reject(SubmissionRowViewModel? row) => ProcessRow(row, SubmissionStatus.Rejected);

    private async Task ProcessRow(SubmissionRowViewModel? row, SubmissionStatus status)
    {
        if (row is null || row.IsBusy) return;
        if (status == SubmissionStatus.Rejected && !Ui.Confirm($"Reject entry #{row.Id} ({row.Operator}, quantity {row.Quantity:N0})?")) return;
        row.IsBusy = true;
        try
        {
            if (await _service.ProcessAsync([row.Id], status) == 0)
            {
                Queue.Remove(row); // already processed elsewhere
                ScheduleKpis();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "{Action} of submission {Id} failed", status, row.Id);
            Ui.Error($"Could not update entry #{row.Id}. It remains pending.\n\n{ex.Message}");
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    [RelayCommand]
    private Task AcceptSelected() => ProcessSelected(SubmissionStatus.Done);

    [RelayCommand]
    private Task RejectSelected() => ProcessSelected(SubmissionStatus.Rejected);

    private Task ProcessSelected(SubmissionStatus status) => RunAsync(async () =>
    {
        var rows = Queue.Where(r => r.IsSelected).ToList();
        if (rows.Count == 0) return;
        var verb = status == SubmissionStatus.Done ? "Accept" : "Reject";
        if (!Ui.Confirm($"{verb} {rows.Count:N0} selected entr{(rows.Count == 1 ? "y" : "ies")} (total quantity {rows.Sum(r => (long)r.Quantity):N0})?")) return;
        var n = await _service.ProcessAsync(rows.Select(r => r.Id).ToList(), status);
        StatusMessage = $"{SubmissionStatusText.Display(status)} {n:N0} entr{(n == 1 ? "y" : "ies")}.";
    });

    [RelayCommand]
    private Task AcceptAll() => ProcessAll(SubmissionStatus.Done);

    [RelayCommand]
    private Task RejectAll() => ProcessAll(SubmissionStatus.Rejected);

    /// <summary>
    /// Every pending entry of the selected trade up to the newest one on screen: an entry that arrives after the click is not
    /// included (it has a higher FCFS sequence). Other filters (operator, room, search) do not narrow "all".
    /// </summary>
    private Task ProcessAll(SubmissionStatus status) => RunAsync(async () =>
    {
        if (Queue.Count == 0) return;
        var upTo = Queue.Max(r => r.Sequence);
        var verb = status == SubmissionStatus.Done ? "Accept" : "Reject";
        var name = SelectedTrade?.Trade.Label is { } label ? $"trade {label}" : "entries recorded before trades";
        var q = Filter.ToQuery();
        var narrowed = _queueCapped || q.OperatorId is not null || q.DeviceId is not null || q.Location is not null || q.Search is not null || q.FromUtc is not null || q.ToUtcExclusive is not null;
        var count = narrowed
            ? $"ALL {PendingCount:N0} pending entries (quantity {PendingQuantity:N0})"
            : $"ALL {Queue.Count:N0} pending entries (quantity {Queue.Sum(r => (long)r.Quantity):N0})";
        if (!Ui.Confirm($"{verb} {count} of {name}?\n\nThis covers every pending entry of the trade, also those hidden by the filters below. Entries that arrive after this moment are not included."))
            return;
        var n = await _service.ProcessTradeAsync(SelectedTradeId, upTo, status);
        StatusMessage = $"{SubmissionStatusText.Display(status)} {n:N0} entr{(n == 1 ? "y" : "ies")}.";
        await ReloadQueueAsync();
    });

    // ------------------------------------------------------------------ totals

    private void ScheduleKpis()
    {
        _kpiTimer.Stop();
        _kpiTimer.Start();
    }

    private async Task RefreshKpisAsync()
    {
        try
        {
            var t = await _trades.GetTotalsAsync(SelectedTradeId);
            Entries = t.Entries;
            Quantity = t.Quantity;
            PendingCount = t.PendingCount;
            PendingQuantity = t.PendingQuantity;
            AcceptedCount = t.AcceptedCount;
            AcceptedQuantity = t.AcceptedQuantity;
            RejectedCount = t.RejectedCount;
            RejectedQuantity = t.RejectedQuantity;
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
    private Task Refresh() => OnNavigatedToAsync();

    [RelayCommand]
    private void ClearActivity() => Activity.Clear();
}
