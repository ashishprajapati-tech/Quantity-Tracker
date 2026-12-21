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
/// The trade runner's screen: per-operator totals of the open trade (left), its entries as they arrive (middle, read-only)
/// and its total with the Submit button (right). Submit needs one click: it records the time and user, accepts the
/// trade's entries and opens the next trade.
/// </summary>
public sealed partial class DashboardViewModel : PageViewModel
{
    private const int QueueLimit = 2000;
    private readonly ISubmissionRepository _submissions;
    private readonly ITradeService _trades;
    private readonly ISettingsService _settings;
    private readonly RuntimeContext _context;
    private Trade? _trade;
    private bool _loaded;
    private bool _reloading;
    private bool _reloadAgain;

    public DashboardViewModel(ISubmissionRepository submissions, ITradeService trades, ISettingsService settings, AppEvents events, RuntimeContext context)
    {
        _submissions = submissions;
        _trades = trades;
        _settings = settings;
        _context = context;
        settings.Changed += _ => Ui.Post(UpdateNextName);

        events.SubmissionCreated += s => Ui.Post(() => OnSubmissionCreated(s));
        events.Notice += n => Ui.Post(() =>
        {
            if (n.Severity is NoticeSeverity.Warning or NoticeSeverity.Error)
            {
                Alerts.Insert(0, new NoticeRow(n.TimestampUtc.ToLocalTime(), n.Severity, n.Message));
                while (Alerts.Count > 5) Alerts.RemoveAt(Alerts.Count - 1);
                OnPropertyChanged(nameof(HasAlerts));
            }
            if (n.Severity == NoticeSeverity.Error) Sounds.Problem();
        });
        trades.Changed += t => Ui.Post(() =>
        {
            if (t.Status == TradeStatus.Open && t.Id != TradeId) _ = ReloadAsync();
        });
    }

    public override string Title => "Live trade";
    public override string Icon => "\uE80F";

    public ObservableCollection<OperatorTotalRow> Operators { get; } = [];
    public ObservableCollection<LiveEntryRow> Queue { get; } = [];
    public ObservableCollection<NoticeRow> Alerts { get; } = [];

    [ObservableProperty] private int _tradeId;
    [ObservableProperty] private string _tradeName = "";
    [ObservableProperty] private string _openedAt = "";
    [ObservableProperty] private long _total;
    [ObservableProperty] private int _entryCount;
    [ObservableProperty] private string _nextName = "";
    [ObservableProperty] private string _lastSubmitted = "No trade submitted yet.";
    [ObservableProperty] private bool _isSubmitting;
    [ObservableProperty] private bool _queueCapped;

    public string EntryText => EntryCount == 1 ? "1 entry" : $"{EntryCount:N0} entries";
    public string OperatorCaption => Operators.Count == 1 ? "1 active" : $"{Operators.Count} active";
    public bool HasOperators => Operators.Count > 0;
    public bool HasAlerts => Alerts.Count > 0;
    /// <summary>Submit is offered once the trade has an entry; a second click while saving does nothing.</summary>
    public bool CanSubmit => EntryCount > 0 && !IsSubmitting && TradeId > 0;

    partial void OnEntryCountChanged(int value)
    {
        OnPropertyChanged(nameof(EntryText));
        OnPropertyChanged(nameof(CanSubmit));
        SubmitCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsSubmittingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSubmit));
        SubmitCommand.NotifyCanExecuteChanged();
    }

    public override async Task OnNavigatedToAsync()
    {
        await ReloadAsync();
        _loaded = true;
    }

    /// <summary>Loads the open trade (opening one if needed), its entries and per-operator totals.</summary>
    private async Task ReloadAsync()
    {
        // UI thread only. A reload asked for while one runs is run once more afterwards, so the last state always wins.
        if (_reloading)
        {
            _reloadAgain = true;
            return;
        }
        _reloading = true;
        try
        {
            do
            {
                _reloadAgain = false;
                await LoadOnceAsync();
            } while (_reloadAgain);
        }
        finally
        {
            _reloading = false;
        }
    }

    private async Task LoadOnceAsync()
    {
        try
        {
            var trade = await _trades.GetOpenAsync();
            var entries = await _submissions.QueryAsync(new SubmissionQuery { TradeId = trade.Id, Take = QueueLimit });
            var totals = await _trades.GetTotalsAsync(trade.Id);
            var perOperator = await _trades.GetOperatorTotalsAsync(trade.Id);

            StatusMessage = null;
            ShowTrade(trade);
            Queue.Clear();
            foreach (var s in entries) Queue.Add(new LiveEntryRow(s));
            QueueCapped = entries.Count >= QueueLimit;
            Operators.Clear();
            foreach (var o in perOperator) Operators.Add(new OperatorTotalRow(o.OperatorId, o.Operator, o.Device, o.Entries, o.Quantity));
            Total = totals.Quantity;
            EntryCount = totals.Entries;
            OperatorsChanged();

            var last = await _trades.GetLastSubmittedAsync();
            if (last is not null && !LastSubmitted.StartsWith(last.Name + " ", StringComparison.Ordinal))
            {
                var t = await _trades.GetTotalsAsync(last.Id);
                LastSubmitted = SubmittedText(last, t);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Loading the open trade failed");
            StatusMessage = "Could not load the trade: " + ex.Message;
        }
    }

    private void ShowTrade(Trade trade)
    {
        _trade = trade;
        TradeId = trade.Id;
        TradeName = trade.Name;
        OpenedAt = trade.OpenedAtUtc.ToLocalTime().ToString("HH:mm:ss");
        UpdateNextName();
        OnPropertyChanged(nameof(CanSubmit));
        SubmitCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The name the next trade will get (shown on the Submit button).</summary>
    private void UpdateNextName()
    {
        if (_trade is null) return;
        try { NextName = TradeNames.Preview(_settings.Current.TradeNaming, _trade, DateTime.Now, 1)[0]; }
        catch (Exception ex) { Log.Warning(ex, "Could not work out the next trade name"); NextName = ""; }
    }

    private static string SubmittedText(Trade t, TradeTotals totals) =>
        $"{t.Name} (#{t.Id}) submitted at {t.SubmittedAtUtc?.ToLocalTime():HH:mm:ss.ffffff} by {t.SubmittedBy} · total {totals.Quantity:N0} ({totals.Entries:N0} entries)";

    private void OnSubmissionCreated(Submission s)
    {
        Sounds.Submitted();
        if (!_loaded) return;
        if (s.TradeId != TradeId)
        {
            _ = ReloadAsync(); // a trade we have not seen yet (opened by the first entry)
            return;
        }
        if (Queue.Any(r => r.Id == s.Id)) return;

        var row = new LiveEntryRow(s) { IsNew = true };
        Queue.Insert(0, row);
        if (Queue.Count > QueueLimit) Queue.RemoveAt(Queue.Count - 1);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) => { timer.Stop(); row.IsNew = false; };
        timer.Start();

        Total += s.Quantity;
        EntryCount++;
        var op = Operators.FirstOrDefault(o => o.OperatorId == s.OperatorId);
        if (op is null) Operators.Add(op = new OperatorTotalRow(s.OperatorId, s.OperatorNameSnapshot, s.LogicalDeviceIdSnapshot, 0, 0));
        op.Add(s);
        // Biggest total first.
        var sorted = Operators.OrderByDescending(o => o.Quantity).ThenBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        for (var i = 0; i < sorted.Count; i++)
        {
            var at = Operators.IndexOf(sorted[i]);
            if (at != i) Operators.Move(at, i);
        }
        OperatorsChanged();
    }

    private void OperatorsChanged()
    {
        OnPropertyChanged(nameof(OperatorCaption));
        OnPropertyChanged(nameof(HasOperators));
    }

    /// <summary>One click, no confirmation: submits the trade on screen and shows the next one.</summary>
    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private async Task Submit()
    {
        if (!CanSubmit) return;
        IsSubmitting = true;
        try
        {
            var result = await _trades.SubmitAsync(TradeId, _context.UserName);
            if (result is not null) LastSubmitted = SubmittedText(result.Submitted, result.Totals);
            await ReloadAsync();
        }
        catch (DomainValidationException ex)
        {
            Ui.Warn(ex.Message);
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Submitting trade {Trade} failed", TradeId);
            Ui.Error($"The trade was NOT submitted. It is still open and nothing was lost.\n\n{ex.Message}");
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    [RelayCommand]
    private void ClearAlerts()
    {
        Alerts.Clear();
        OnPropertyChanged(nameof(HasAlerts));
    }
}

/// <summary>One operator's (numpad's) running total in the open trade.</summary>
public sealed partial class OperatorTotalRow(int? operatorId, string name, string device, int entries, long quantity) : ObservableObject
{
    public int? OperatorId { get; } = operatorId;
    [ObservableProperty] private string _name = name;
    [ObservableProperty] private string _device = device;
    [ObservableProperty] private int _entries = entries;
    [ObservableProperty] private long _quantity = quantity;

    public string Detail => $"{Device} · {(Entries == 1 ? "1 entry" : $"{Entries:N0} entries")}";

    partial void OnEntriesChanged(int value) => OnPropertyChanged(nameof(Detail));
    partial void OnDeviceChanged(string value) => OnPropertyChanged(nameof(Detail));

    public void Add(Submission s)
    {
        Name = s.OperatorNameSnapshot;
        Device = s.LogicalDeviceIdSnapshot;
        Entries++;
        Quantity += s.Quantity;
    }
}

/// <summary>One entry in the live queue (read-only).</summary>
public sealed partial class LiveEntryRow(Submission s) : ObservableObject
{
    public long Id { get; } = s.Id;
    public long Sequence { get; } = s.FcfsSequence;
    public string Time { get; } = s.SubmittedAtUtc.ToLocalTime().ToString("HH:mm:ss");
    public string Operator { get; } = s.OperatorNameSnapshot;
    public string Device { get; } = s.LogicalDeviceIdSnapshot;
    public int Quantity { get; } = s.Quantity;
    [ObservableProperty] private bool _isNew;
}
