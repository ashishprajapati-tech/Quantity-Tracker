using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;

namespace QuantityTracker.Desktop.ViewModels;

/// <summary>
/// Trades: create (with the custom fields from Settings), start, end, edit and delete. Only one trade runs at a time;
/// numpad entries are recorded only while a trade is running.
/// </summary>
public sealed partial class TradesViewModel : PageViewModel
{
    private readonly ITradeService _trades;
    private readonly ISettingsService _settings;
    private readonly RuntimeContext _context;

    public TradesViewModel(ITradeService trades, ISettingsService settings, RuntimeContext context)
    {
        _trades = trades;
        _settings = settings;
        _context = context;
        trades.Changed += t => Ui.Post(() => _ = RunAsync(ReloadAsync));
    }

    public override string Title => "Trades";
    public override string Icon => "\uE8F1";

    public ObservableCollection<TradeRowViewModel> Trades { get; } = [];
    public ObservableCollection<TradeFieldInput> Fields { get; } = [];

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private int? _editingId;
    [ObservableProperty] private string _formTitle = "New trade";
    [ObservableProperty] private string _saveText = "Create trade";
    [ObservableProperty] private string _runningText = "";
    [ObservableProperty] private bool _isRunning;

    public bool IsEditing => EditingId is not null;
    partial void OnEditingIdChanged(int? value)
    {
        OnPropertyChanged(nameof(IsEditing));
        FormTitle = value is int id ? $"Edit trade #{id}" : "New trade";
        SaveText = value is null ? "Create trade" : "Save changes";
    }

    public override async Task OnNavigatedToAsync()
    {
        if (EditingId is null) ResetForm();
        await RunAsync(ReloadAsync);
    }

    private async Task ReloadAsync()
    {
        var list = await _trades.GetAllAsync();
        Trades.Clear();
        var anyRunning = list.Any(t => t.Trade.Status == TradeStatus.Running);
        foreach (var t in list) Trades.Add(new TradeRowViewModel(t, anyRunning));
        var running = list.FirstOrDefault(t => t.Trade.Status == TradeStatus.Running)?.Trade;
        IsRunning = running is not null;
        RunningText = running is null
            ? "No trade is running: numpad entries are discarded. Create a trade (or pick a draft below) and press Start."
            : $"Running: {running.Label} since {running.StartedAtUtc?.ToLocalTime():yyyy-MM-dd HH:mm}. Entries are recorded under this trade.";
    }

    private void ResetForm(Trade? trade = null)
    {
        EditingId = trade?.Id;
        Name = trade?.Name ?? "";
        Fields.Clear();
        var values = trade?.Fields ?? [];
        foreach (var d in _settings.Current.TradeFields)
            Fields.Add(new TradeFieldInput(d, values.FirstOrDefault(v => string.Equals(v.Label, d.Label, StringComparison.OrdinalIgnoreCase))?.Value));
    }

    [RelayCommand]
    private Task Save() => RunAsync(async () =>
    {
        var input = new TradeInput(Name, Fields.ToDictionary(f => f.Label, f => (string?)f.Value, StringComparer.OrdinalIgnoreCase));
        if (EditingId is int id)
        {
            await _trades.UpdateAsync(id, input, _context.UserName);
            StatusMessage = $"Trade #{id} saved.";
        }
        else
        {
            var t = await _trades.CreateAsync(input, _context.UserName);
            StatusMessage = $"Trade {t.Label} created as Draft. Press Start when the trade begins.";
        }
        ResetForm();
    });

    [RelayCommand]
    private void CancelEdit() => ResetForm();

    [RelayCommand]
    private void Edit(TradeRowViewModel? row)
    {
        if (row is null) return;
        ResetForm(row.Trade);
    }

    [RelayCommand]
    private Task Start(TradeRowViewModel? row) => RunAsync(async () =>
    {
        if (row is null) return;
        if (!Ui.Confirm($"Start trade {row.Trade.Label}?\n\nFrom now on every numpad entry is recorded under this trade.")) return;
        await _trades.StartAsync(row.Trade.Id, _context.UserName);
        StatusMessage = $"Trade {row.Trade.Label} started.";
    });

    [RelayCommand]
    private Task End(TradeRowViewModel? row) => RunAsync(async () =>
    {
        if (row is null) return;
        var pending = row.Totals.PendingCount;
        if (!Ui.Confirm($"End trade {row.Trade.Label}?\n\nNumpad entries are discarded until another trade is started." +
                        (pending > 0 ? $"\n{pending:N0} entries are still pending; they can still be accepted after the trade has ended." : ""))) return;
        await _trades.CloseAsync(row.Trade.Id, _context.UserName);
        StatusMessage = $"Trade {row.Trade.Label} ended.";
    });

    [RelayCommand]
    private Task Delete(TradeRowViewModel? row) => RunAsync(async () =>
    {
        if (row is null) return;
        if (!Ui.Confirm($"Delete draft trade {row.Trade.Label}?")) return;
        await _trades.DeleteAsync(row.Trade.Id, _context.UserName);
        if (EditingId == row.Trade.Id) ResetForm();
        StatusMessage = $"Trade {row.Trade.Label} deleted.";
    });

    [RelayCommand]
    private void OperatorReport(TradeRowViewModel? row)
    {
        if (row is null) return;
        ((MainViewModel)App.Services.GetService(typeof(MainViewModel))!).NavigateToReports(row.Trade.Id);
    }

    [RelayCommand]
    private Task Refresh() => RunAsync(ReloadAsync);
}

public sealed class TradeRowViewModel(TradeSummary summary, bool anotherRunning)
{
    public Trade Trade { get; } = summary.Trade;
    public TradeTotals Totals { get; } = summary.Totals;
    public int Id => Trade.Id;
    public string Name => Trade.Name;
    public string State => TradeOption.State(Trade.Status);
    public string Fields => TradeFields.Summary(Trade.Fields);
    public string? Started => Trade.StartedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string? Ended => Trade.ClosedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string Pending => $"{Totals.PendingCount:N0} / {Totals.PendingQuantity:N0}";
    public string Accepted => $"{Totals.AcceptedCount:N0} / {Totals.AcceptedQuantity:N0}";
    public string Rejected => $"{Totals.RejectedCount:N0} / {Totals.RejectedQuantity:N0}";
    public bool CanStart => Trade.Status == TradeStatus.Draft && !anotherRunning;
    public bool CanEnd => Trade.Status == TradeStatus.Running;
    public bool CanEdit => Trade.Status != TradeStatus.Closed;
    public bool CanDelete => Trade.Status == TradeStatus.Draft && Totals.Entries == 0;
    public bool IsRunning => Trade.Status == TradeStatus.Running;
}

/// <summary>One custom field on the trade form.</summary>
public sealed partial class TradeFieldInput : ObservableObject
{
    public TradeFieldInput(TradeFieldDefinition definition, string? value)
    {
        Definition = definition;
        _value = value ?? "";
        Options = definition.Options ?? [];
    }

    public TradeFieldDefinition Definition { get; }
    public string Label => Definition.Label;
    public string Caption => Definition.Required ? Label + " *" : Label;
    public IReadOnlyList<string> Options { get; }
    public bool IsDropdown => Definition.Type == TradeFieldType.Dropdown;
    public bool IsDate => Definition.Type == TradeFieldType.Date;
    public bool IsTextBox => !IsDropdown && !IsDate;
    public string Hint => Definition.Type == TradeFieldType.Number ? "number" : "";

    [ObservableProperty] private string _value;

    /// <summary>For the date picker.</summary>
    public DateTime? DateValue
    {
        get => DateTime.TryParseExact(Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        set
        {
            Value = value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
            OnPropertyChanged();
        }
    }
}
