using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;
using Serilog;

namespace QuantityTracker.Desktop.ViewModels;

public abstract partial class PageViewModel : ObservableObject
{
    public abstract string Title { get; }
    /// <summary>Segoe Fluent Icons / MDL2 glyph.</summary>
    public abstract string Icon { get; }

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _statusMessage;

    public virtual Task OnNavigatedToAsync() => Task.CompletedTask;

    protected async Task RunAsync(Func<Task> work, string? successMessage = null)
    {
        try
        {
            IsBusy = true;
            StatusMessage = null;
            await work();
            if (successMessage is not null) StatusMessage = successMessage;
        }
        catch (DomainValidationException ex)
        {
            Ui.Warn(ex.Message);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "{Page}: operation failed", Title);
            Ui.Error($"The operation failed:\n\n{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed record Option(int? Id, string Label)
{
    public override string ToString() => Label;
}

public sealed record NoticeRow(DateTime TimestampLocal, NoticeSeverity Severity, string Message)
{
    public string Time => TimestampLocal.ToString("HH:mm:ss");
}

/// <summary>One submission row (dashboard queue, history).</summary>
public sealed partial class SubmissionRowViewModel(Submission s) : ObservableObject
{
    public Submission Model { get; private set; } = s;
    public long Id => Model.Id;
    public string Operator => Model.OperatorNameSnapshot;
    public string? Location => Model.LocationSnapshot;
    public string Device => Model.LogicalDeviceIdSnapshot;
    public string? HubPort => Model.HubPortSnapshot;
    public int Quantity => Model.Quantity;
    public string Date => Model.SubmittedAtUtc.ToLocalTime().ToString("yyyy-MM-dd");
    public string Time => Model.SubmittedAtUtc.ToLocalTime().ToString("HH:mm:ss.ffffff");
    public string StatusText => SubmissionStatusText.Display(Model.Status);
    public bool IsPending => Model.Status == SubmissionStatus.Pending;
    public string? ProcessedAt => Model.ProcessedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.ffffff");
    public string? ProcessedBy => Model.ProcessedBy;
    public string Source => Model.Source;

    public long Sequence => Model.FcfsSequence;
    public int? TradeId => Model.TradeId;
    /// <summary>Trade label, filled in by the page that shows the row.</summary>
    public string? Trade { get; set; }

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isNew;
    [ObservableProperty] private bool _isSelected;

    public void MarkProcessedLocally(SubmissionStatus status, string user)
    {
        if (Model.Status != SubmissionStatus.Pending) return;
        Model.Status = status;
        Model.ProcessedAtUtc = DateTime.UtcNow;
        Model.ProcessedBy = user;
        OnPropertyChanged(string.Empty);
    }
}

/// <summary>Operator / room / device / status / date / search filters shared by Dashboard, History and Reports.</summary>
public sealed partial class FilterBarViewModel : ObservableObject
{
    public const string AllRooms = "All rooms";
    private static readonly Option AllOperators = new(null, "All operators");
    private static readonly Option AllDevices = new(null, "All devices");
    public static readonly Option AllTrades = new(null, "All trades");
    /// <summary>Entries recorded before trades existed.</summary>
    public static readonly Option NoTrade = new(-1, "Before trades (no trade)");

    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private bool _suspend;

    public FilterBarViewModel(bool showStatus, bool showSearch, string defaultStatus = "All", bool showTrade = false)
    {
        ShowStatus = showStatus;
        ShowSearch = showSearch;
        ShowTrade = showTrade;
        Trades.Add(AllTrades);
        _selectedTrade = AllTrades;
        _selectedStatus = defaultStatus;
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            Changed?.Invoke();
        };
        Operators.Add(AllOperators);
        Devices.Add(AllDevices);
        Rooms.Add(AllRooms);
        _selectedOperator = AllOperators;
        _selectedDevice = AllDevices;
        _selectedRoom = AllRooms;
    }

    public bool ShowStatus { get; }
    public bool ShowSearch { get; }
    public bool ShowTrade { get; }
    public ObservableCollection<Option> Trades { get; } = [];
    public ObservableCollection<Option> Operators { get; } = [];
    public ObservableCollection<Option> Devices { get; } = [];
    public ObservableCollection<string> Rooms { get; } = [];
    public IReadOnlyList<string> Statuses { get; } = ["All", SubmissionStatusText.Pending, SubmissionStatusText.Accepted];
    /// <summary>Trade id → "name (#id)" for the Trade column.</summary>
    public Dictionary<int, string> TradeLabels { get; } = [];

    [ObservableProperty] private Option? _selectedTrade;
    [ObservableProperty] private Option? _selectedOperator;
    [ObservableProperty] private Option? _selectedDevice;
    [ObservableProperty] private string? _selectedRoom;
    [ObservableProperty] private string _selectedStatus;
    [ObservableProperty] private DateTime? _fromDate;
    [ObservableProperty] private DateTime? _toDate;
    [ObservableProperty] private string _searchText = "";

    public event Action? Changed;

    partial void OnSelectedTradeChanged(Option? value) => Fire();
    partial void OnSelectedOperatorChanged(Option? value) => Fire();
    partial void OnSelectedDeviceChanged(Option? value) => Fire();
    partial void OnSelectedRoomChanged(string? value) => Fire();
    partial void OnSelectedStatusChanged(string value) => Fire();
    partial void OnFromDateChanged(DateTime? value) => Fire();
    partial void OnToDateChanged(DateTime? value) => Fire();
    partial void OnSearchTextChanged(string value) => Fire();

    private void Fire()
    {
        if (_suspend) return;
        _debounce.Stop();
        _debounce.Start();
    }

    public async Task LoadOptionsAsync(IOperatorService operators, IDeviceRepository devices)
    {
        var ops = await operators.GetOperatorsAsync();
        var devs = await devices.GetAllAsync(includeRetired: true);
        _suspend = true;
        try
        {
            var opId = SelectedOperator?.Id;
            var devId = SelectedDevice?.Id;
            var room = SelectedRoom;

            Operators.Clear();
            Operators.Add(AllOperators);
            foreach (var o in ops) Operators.Add(new Option(o.Operator.Id, o.Operator.IsActive ? o.Operator.Name : o.Operator.Name + " (inactive)"));
            Devices.Clear();
            Devices.Add(AllDevices);
            foreach (var d in devs.OrderBy(d => d.LogicalDeviceId)) Devices.Add(new Option(d.Id, d.IsRetired ? d.LogicalDeviceId + " (removed)" : d.LogicalDeviceId));
            Rooms.Clear();
            Rooms.Add(AllRooms);
            foreach (var r in ops.Select(o => o.Operator.Location).Concat(devs.Select(d => d.Location))
                         .Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).Order())
                Rooms.Add(r!);

            SelectedOperator = Operators.FirstOrDefault(o => o.Id == opId) ?? AllOperators;
            SelectedDevice = Devices.FirstOrDefault(o => o.Id == devId) ?? AllDevices;
            SelectedRoom = Rooms.Contains(room ?? "") ? room : AllRooms;
        }
        finally
        {
            _suspend = false;
        }
    }

    /// <summary>The trade filter lists the most recent trades (older ones: use the Trade report).</summary>
    public async Task LoadTradesAsync(ITradeService trades)
    {
        var list = await trades.QueryAsync(new TradeQuery { Take = 500 });
        _suspend = true;
        try
        {
            var keep = SelectedTrade?.Id;
            Trades.Clear();
            Trades.Add(AllTrades);
            TradeLabels.Clear();
            foreach (var t in list)
            {
                Trades.Add(new Option(t.Trade.Id, TradeOption.Label(t.Trade)));
                TradeLabels[t.Trade.Id] = t.Trade.Label;
            }
            Trades.Add(NoTrade);
            SelectedTrade = Trades.FirstOrDefault(o => o.Id == keep) ?? AllTrades;
        }
        finally
        {
            _suspend = false;
        }
    }

    public void SelectTrade(int tradeId)
    {
        _suspend = true;
        SelectedTrade = Trades.FirstOrDefault(o => o.Id == tradeId) ?? AllTrades;
        _suspend = false;
    }

    public void SelectOperator(int operatorId)
    {
        _suspend = true;
        SelectedOperator = Operators.FirstOrDefault(o => o.Id == operatorId) ?? AllOperators;
        _suspend = false;
    }

    public SubmissionStatus? Status => SubmissionStatusText.Parse(SelectedStatus);
    public int? TradeId => SelectedTrade?.Id is int id && id > 0 ? id : null;
    public bool WithoutTrade => SelectedTrade?.Id == NoTrade.Id;
    public string? Room => SelectedRoom is null or AllRooms ? null : SelectedRoom;
    public DateTime? FromUtc => FromDate?.Date.ToUniversalTime();
    public DateTime? ToUtcExclusive => ToDate?.Date.AddDays(1).ToUniversalTime();

    public SubmissionQuery ToQuery(SubmissionStatus? forcedStatus = null, int take = 1000) => new()
    {
        Status = forcedStatus ?? (ShowStatus ? Status : null),
        OperatorId = SelectedOperator?.Id,
        DeviceId = SelectedDevice?.Id,
        Location = Room,
        FromUtc = FromUtc,
        ToUtcExclusive = ToUtcExclusive,
        Search = ShowSearch && !string.IsNullOrWhiteSpace(SearchText) ? SearchText.Trim() : null,
        Take = take,
        TradeId = TradeId,
        WithoutTrade = WithoutTrade,
    };

    /// <summary>Client-side equivalent of the query for live inserts (search excluded: re-query handles it).</summary>
    public bool Matches(Submission s) =>
        (TradeId is not int trade || s.TradeId == trade)
        && (!WithoutTrade || s.TradeId is null)
        && (SelectedOperator?.Id is not int op || s.OperatorId == op)
        && (SelectedDevice?.Id is not int dev || s.DeviceId == dev)
        && (Room is null || string.Equals(s.LocationSnapshot, Room, StringComparison.OrdinalIgnoreCase))
        && (FromUtc is not DateTime f || s.SubmittedAtUtc >= f)
        && (ToUtcExclusive is not DateTime t || s.SubmittedAtUtc < t)
        && (!ShowSearch || string.IsNullOrWhiteSpace(SearchText)
            || s.OperatorNameSnapshot.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase)
            || s.LogicalDeviceIdSnapshot.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase)
            || (s.LocationSnapshot?.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase) ?? false)
            || s.Quantity.ToString() == SearchText.Trim()
            || s.Id.ToString() == SearchText.Trim());

    [RelayCommand]
    private void Clear()
    {
        _suspend = true;
        SelectedTrade = AllTrades;
        SelectedOperator = AllOperators;
        SelectedDevice = AllDevices;
        SelectedRoom = AllRooms;
        if (ShowStatus) SelectedStatus = Statuses[0];
        FromDate = null;
        ToDate = null;
        SearchText = "";
        _suspend = false;
        Changed?.Invoke();
    }
}

public static class TradeOption
{
    public static string State(TradeStatus s) => s == TradeStatus.Open ? "Open" : "Submitted";
    public static string Label(Trade t) => $"{(t.Status == TradeStatus.Open ? "● " : "")}{t.Name} (#{t.Id})";
}
