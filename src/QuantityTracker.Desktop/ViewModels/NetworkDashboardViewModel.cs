using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.Client;
using QuantityTracker.Contracts;
using QuantityTracker.Desktop.Services;
using QuantityTracker.Infrastructure;
using Serilog;

namespace QuantityTracker.Desktop.ViewModels;

/// <summary>
/// The desktop dashboard as an administrator client of the central network server (operators on phones/tablets/PCs).
/// The server is the single authority: this page never writes to a database; it shows the server's FCFS queue in sequence
/// order and sends Accept / Reject / trade / PIN / session actions through the HTTPS API. Local USB-numpad mode (the other pages) is unchanged.
/// </summary>
public sealed partial class NetworkDashboardViewModel : PageViewModel, IDisposable
{
    private readonly AppPaths _paths;
    private readonly string _settingsFile;
    private readonly DispatcherTimer _kpiTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private AdminApiClient? _api;
    private LiveQueueClient? _live;

    public NetworkDashboardViewModel(AppPaths paths)
    {
        _paths = paths;
        _settingsFile = Path.Combine(paths.Root, "network-dashboard.json");
        LoadConnectionSettings();
        _kpiTimer.Tick += async (_, _) => { _kpiTimer.Stop(); await RefreshKpisAsync(); };
        _pollTimer.Tick += async (_, _) => await RefreshKpisAsync();
    }

    public override string Title => "Network";
    public override string Icon => "\uE968";

    // ------------------------------------------------------------------ connection
    [ObservableProperty] private string _serverUrl = "https://localhost:5443/";
    [ObservableProperty] private string _userName = "";
    [ObservableProperty] private string _certificateThumbprint = "";
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isAdministrator;
    [ObservableProperty] private string _connectionText = "Not connected";
    [ObservableProperty] private string _signedInAs = "";
    [ObservableProperty] private bool _serverIsSimulation;

    [RelayCommand]
    private async Task ConnectAsync(object? passwordBox)
    {
        var password = (passwordBox as PasswordBox)?.Password ?? "";
        if (!Uri.TryCreate(ServerUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            Ui.Warn("Enter the server address starting with https://, for example https://qt-server:5443/");
            return;
        }
        if (!uri.AbsoluteUri.EndsWith('/')) uri = new Uri(uri.AbsoluteUri + "/");
        await RunAsync(async () =>
        {
            await DisconnectCoreAsync();
            var api = new AdminApiClient(uri, string.IsNullOrWhiteSpace(CertificateThumbprint) ? null : CertificateThumbprint.Trim());
            try
            {
                var session = await api.LoginAsync(UserName.Trim(), password);
                if (passwordBox is PasswordBox pb) pb.Clear();
                _api = api;
                SignedInAs = $"{session.DisplayName} ({session.Role})";
                IsAdministrator = session.Role == "Administrator";
                ServerIsSimulation = session.IsSimulation;
                SaveConnectionSettings();

                var live = new LiveQueueClient(api);
                live.Changed += items => Ui.Post(() => { SyncQueue(items); _kpiTimer.Stop(); _kpiTimer.Start(); });
                live.StateChanged += s => Ui.Post(() => OnLiveState(s));
                live.PresenceChanged += n => Ui.Post(() => ActiveOperators = n);
                live.TradeChanged += t => Ui.Post(() => { _ = LoadTradesAsync(); _kpiTimer.Stop(); _kpiTimer.Start(); });
                live.Error += ex => Log.Warning(ex, "Network dashboard: reconciliation failed");
                _live = live;
                await LoadTradesAsync();
                await live.StartAsync();
                IsConnected = true;
                _pollTimer.Start();
                await RefreshKpisAsync();
                if (IsAdministrator) { await RefreshSessionsAsync(); await RefreshOperatorsAsync(); }
            }
            catch (ServerApiException ex)
            {
                api.Dispose();
                _api = null;
                Ui.Warn(ex.Message);
            }
        });
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        if (_api is not null) try { await _api.LogoutAsync(); } catch (ServerApiException) { /* already gone */ }
        await DisconnectCoreAsync();
    }

    private async Task DisconnectCoreAsync()
    {
        _pollTimer.Stop();
        if (_live is not null) { try { await _live.DisposeAsync(); } catch (Exception ex) { Log.Debug(ex, "hub dispose"); } }
        _live = null;
        _api?.Dispose();
        _api = null;
        IsConnected = false;
        ConnectionText = "Not connected";
        SignedInAs = "";
        Queue.Clear();
        _allPending = [];
        TradeOptions.Clear();
        HistoryTradeOptions.Clear();
        SelectedTradeOption = null;
        _lastRunningId = null;
    }

    private void OnLiveState(LiveConnectionState s)
    {
        ConnectionText = s switch
        {
            LiveConnectionState.Connected => "Live",
            LiveConnectionState.Connecting => "Connecting…",
            LiveConnectionState.Reconnecting => "Connection lost – reconnecting (queue may be out of date)",
            _ => IsConnected ? "Disconnected" : "Not connected",
        };
    }

    // ------------------------------------------------------------------ trades
    public ObservableCollection<NetworkTradeOption> TradeOptions { get; } = [];
    public ObservableCollection<NetworkTradeOption> HistoryTradeOptions { get; } = [];
    [ObservableProperty] private NetworkTradeOption? _selectedTradeOption;
    [ObservableProperty] private string _tradeState = "";
    [ObservableProperty] private string _tradeInfo = "";
    [ObservableProperty] private bool _isTradeRunning;
    [ObservableProperty] private string _runningTradeText = "";
    [ObservableProperty] private bool _canStartTrade;
    [ObservableProperty] private bool _canEndTrade;
    [ObservableProperty] private bool _rejectEnabled;
    private bool _loadingTrades;
    private int? _lastRunningId;

    /// <summary>Reloads the trade list; keeps the current choice, otherwise selects the running trade (or the newest one).</summary>
    private async Task LoadTradesAsync()
    {
        if (_api is null) return;
        List<TradeDto> trades;
        try { trades = await _api.TradesAsync(); }
        catch (ServerApiException ex) { Log.Warning(ex, "Network dashboard: trades unavailable"); return; }

        var keepId = SelectedTradeOption?.Id;
        var keepNoTrade = SelectedTradeOption?.IsNoTrade == true;
        var keepHistory = HistoryTrade;
        _loadingTrades = true;
        try
        {
            TradeOptions.Clear();
            foreach (var t in trades.OrderByDescending(t => t.Id)) TradeOptions.Add(NetworkTradeOption.Of(t));
            TradeOptions.Add(NetworkTradeOption.NoTrade);

            HistoryTradeOptions.Clear();
            HistoryTradeOptions.Add(NetworkTradeOption.All);
            foreach (var o in TradeOptions) HistoryTradeOptions.Add(o);
            HistoryTrade = keepHistory is null ? NetworkTradeOption.All
                : HistoryTradeOptions.FirstOrDefault(o => o.Same(keepHistory)) ?? NetworkTradeOption.All;

            var running = TradeOptions.FirstOrDefault(o => o.Trade?.Status == "Running");
            IsTradeRunning = running is not null;
            RunningTradeText = running is null
                ? "No trade is running – operators cannot send entries. Create a trade in the web console (Trades tab) and start it here."
                : $"Running: {running.Label}";
            // A newly started trade is shown at once; otherwise the admin's choice is kept.
            var newlyStarted = running is not null && running.Id != _lastRunningId;
            _lastRunningId = running?.Id;
            SelectedTradeOption =
                (newlyStarted ? null : keepNoTrade ? NetworkTradeOption.NoTrade : TradeOptions.FirstOrDefault(o => o.Id is not null && o.Id == keepId))
                ?? running ?? TradeOptions.FirstOrDefault(o => o.Trade is not null) ?? NetworkTradeOption.NoTrade;
        }
        finally { _loadingTrades = false; }
        ApplyTradeSelection();
    }

    partial void OnSelectedTradeOptionChanged(NetworkTradeOption? value)
    {
        if (_loadingTrades) return;
        ApplyTradeSelection();
    }

    private void ApplyTradeSelection()
    {
        var o = SelectedTradeOption;
        var t = o?.Trade;
        TradeState = o is null ? "" : o.IsNoTrade ? "No trade" : t!.Status;
        TradeInfo = t is null
            ? (o?.IsNoTrade == true ? "Entries recorded before trades were introduced." : "")
            : string.Join(" · ", new[]
            {
                t.StartedAtUtc is { } s ? $"started {s.ToLocalTime():dd-MMM-yyyy HH:mm} by {t.StartedBy}" : "not started",
                t.ClosedAtUtc is { } c ? $"ended {c.ToLocalTime():dd-MMM-yyyy HH:mm} by {t.ClosedBy}" : null,
                t.Fields.Count == 0 ? null : string.Join(", ", t.Fields.Where(f => !string.IsNullOrWhiteSpace(f.Value)).Select(f => $"{f.Label}: {f.Value}")),
            }.Where(x => !string.IsNullOrWhiteSpace(x)));
        CanStartTrade = IsAdministrator && t?.Status == "Draft" && !IsTradeRunning;
        CanEndTrade = IsAdministrator && t?.Status == "Running";
        Queue.Clear();
        SyncQueue(_allPending);
        _kpiTimer.Stop();
        _kpiTimer.Start();
    }

    [RelayCommand]
    private async Task StartTradeAsync()
    {
        if (_api is null || SelectedTradeOption?.Trade is not { } t) return;
        if (!Ui.Confirm($"Start trade {SelectedTradeOption.Label}?\n\nOperators can send entries from now until the trade is ended.")) return;
        await RunAsync(() => _api.StartTradeAsync(t.Id), "Trade started.");
        await LoadTradesAsync();
    }

    [RelayCommand]
    private async Task EndTradeAsync()
    {
        if (_api is null || SelectedTradeOption?.Trade is not { } t) return;
        var pending = PendingCount > 0 ? $"\n\n{PendingCount:N0} entries are still pending. You can still accept or reject them after the trade has ended." : "";
        if (!Ui.Confirm($"End trade {SelectedTradeOption.Label}?\n\nOperators can no longer send entries until another trade is started.{pending}")) return;
        await RunAsync(() => _api.EndTradeAsync(t.Id), "Trade ended.");
        await LoadTradesAsync();
    }

    // ------------------------------------------------------------------ live queue
    public ObservableCollection<NetworkQueueRow> Queue { get; } = [];
    [ObservableProperty] private string _queueCaption = "";
    [ObservableProperty] private bool _hasQueue;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private bool _allSelected;
    private IReadOnlyList<QueueItemDto> _allPending = [];
    private bool _syncingSelection;

    private bool InSelectedTrade(QueueItemDto i) => SelectedTradeOption is not { } o || i.TradeId == o.Id;

    /// <summary>Applies the reconciled pending view (ascending FCFS sequence), filtered to the selected trade, with minimal changes to the grid.</summary>
    private void SyncQueue(IReadOnlyList<QueueItemDto> all)
    {
        _allPending = all;
        var items = all.Where(InSelectedTrade).ToList();
        var wanted = items.Select(i => i.Sequence).ToHashSet();
        for (var i = Queue.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Queue[i].Sequence)) { Queue[i].PropertyChanged -= OnRowChanged; Queue.RemoveAt(i); }
        var initial = Queue.Count == 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (i < Queue.Count && Queue[i].Sequence == items[i].Sequence) continue;
            var row = new NetworkQueueRow(items[i]) { IsNew = !initial };
            row.PropertyChanged += OnRowChanged;
            Queue.Insert(i, row);
        }
        HasQueue = Queue.Count > 0;
        UpdateSelection();
        QueueCaption = $"{Queue.Count:N0} pending · qty {Queue.Sum(q => (long)q.Quantity):N0} · last sequence {_live?.LastSequence ?? 0}";
    }

    private void OnRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NetworkQueueRow.IsSelected) && !_syncingSelection) UpdateSelection();
    }

    private void UpdateSelection()
    {
        SelectedCount = Queue.Count(r => r.IsSelected);
        _syncingSelection = true;
        AllSelected = Queue.Count > 0 && SelectedCount == Queue.Count;
        _syncingSelection = false;
    }

    partial void OnAllSelectedChanged(bool value)
    {
        if (_syncingSelection) return;
        _syncingSelection = true;
        foreach (var r in Queue) r.IsSelected = value;
        _syncingSelection = false;
        SelectedCount = value ? Queue.Count : 0;
    }

    [RelayCommand]
    private Task AcceptAsync(NetworkQueueRow? row) => ProcessRowsAsync(row is null ? [] : [row], accept: true, confirm: false);

    [RelayCommand]
    private Task RejectAsync(NetworkQueueRow? row) => ProcessRowsAsync(row is null ? [] : [row], accept: false, confirm: true);

    [RelayCommand]
    private Task AcceptSelectedAsync() => ProcessRowsAsync(Queue.Where(r => r.IsSelected).ToList(), accept: true, confirm: false);

    [RelayCommand]
    private Task RejectSelectedAsync() => ProcessRowsAsync(Queue.Where(r => r.IsSelected).ToList(), accept: false, confirm: true);

    private async Task ProcessRowsAsync(IReadOnlyList<NetworkQueueRow> rows, bool accept, bool confirm)
    {
        if (_live is null) return;
        if (rows.Count == 0) { Ui.Warn("Select at least one entry."); return; }
        if (!accept && !RejectEnabled) return;
        if (confirm && !Ui.Confirm(rows.Count == 1
                ? $"Reject entry {rows[0].Sequence} ({rows[0].OperatorNumber} – qty {rows[0].Quantity:N0})?"
                : $"Reject {rows.Count:N0} selected entries (qty {rows.Sum(r => (long)r.Quantity):N0})?")) return;
        foreach (var r in rows) r.IsBusy = true;
        try
        {
            var result = await _live.ProcessAsync(rows.Select(r => r.Item).ToList(), accept);
            StatusMessage = $"{result.Changed:N0} {(accept ? "accepted" : "rejected")}.";
        }
        catch (ServerApiException ex)
        {
            foreach (var r in rows) r.IsBusy = false;
            Ui.Warn(ex.Message);
        }
    }

    [RelayCommand]
    private Task AcceptAllAsync() => ProcessAllAsync(accept: true);

    [RelayCommand]
    private Task RejectAllAsync() => ProcessAllAsync(accept: false);

    /// <summary>Every pending entry of the selected trade up to the last sequence on screen; later arrivals are never included.</summary>
    private async Task ProcessAllAsync(bool accept)
    {
        if (_live is null || SelectedTradeOption is not { } o || Queue.Count == 0) return;
        if (!accept && !RejectEnabled) return;
        var verb = accept ? "Accept" : "Reject";
        if (!Ui.Confirm($"{verb} all {Queue.Count:N0} pending entries of {o.Label} (qty {Queue.Sum(r => (long)r.Quantity):N0})?\n\nEntries that arrive after this moment are not included.")) return;
        await RunAsync(async () =>
        {
            var result = await _live.ProcessAllAsync(o.Id, accept);
            StatusMessage = $"{result.Changed:N0} {(accept ? "accepted" : "rejected")}.";
        });
    }

    [RelayCommand]
    private async Task ResyncAsync()
    {
        if (_live is not null) await _live.ResyncAsync();
        await LoadTradesAsync();
        await RefreshKpisAsync();
    }

    // ------------------------------------------------------------------ KPIs (totals of the selected trade)
    [ObservableProperty] private int _activeOperators;
    [ObservableProperty] private int _registeredOperators;
    [ObservableProperty] private int _entries;
    [ObservableProperty] private long _quantity;
    [ObservableProperty] private int _pendingCount;
    [ObservableProperty] private long _pendingQuantity;
    [ObservableProperty] private int _acceptedCount;
    [ObservableProperty] private long _acceptedQuantity;
    [ObservableProperty] private int _rejectedCount;
    [ObservableProperty] private long _rejectedQuantity;
    [ObservableProperty] private string _serverHealth = "";

    private async Task RefreshKpisAsync()
    {
        if (_api is null) return;
        try
        {
            var k = await _api.KpisAsync(today: true);
            ActiveOperators = k.ActiveOperators;
            RegisteredOperators = k.RegisteredOperators;
            if (SelectedTradeOption is { } o)
            {
                var t = await _api.TradeTotalsAsync(o.Id);
                Entries = t.Entries; Quantity = t.Quantity;
                PendingCount = t.PendingCount; PendingQuantity = t.PendingQuantity;
                AcceptedCount = t.AcceptedCount; AcceptedQuantity = t.AcceptedQuantity;
                RejectedCount = t.RejectedCount; RejectedQuantity = t.RejectedQuantity;
            }
            RejectEnabled = await _api.RejectEnabledAsync();
            var h = await _api.HealthAsync();
            ServerHealth = h is null ? "Server health: unreachable" : $"Server {h.Status} · DB {(h.Database ? "OK" : "FAIL")} · v{h.Version}";
        }
        catch (ServerApiException ex)
        {
            if (ex.Unauthorized) { await DisconnectCoreAsync(); ConnectionText = "Signed out by the server – connect again"; }
            else ServerHealth = ex.Message;
        }
    }

    // ------------------------------------------------------------------ history / CSV
    public ObservableCollection<QueueItemDto> History { get; } = [];
    [ObservableProperty] private DateTime? _historyFrom = DateTime.Today;
    [ObservableProperty] private DateTime? _historyTo = DateTime.Today;
    [ObservableProperty] private string _historySearch = "";
    [ObservableProperty] private string _historyStatus = "All";
    [ObservableProperty] private NetworkTradeOption? _historyTrade;
    public IReadOnlyList<string> Statuses { get; } = ["All", "Pending", "Accepted", "Rejected"];
    private long? _historyCursor;
    [ObservableProperty] private bool _hasMoreHistory;

    /// <summary>A chosen trade covers all of its entries, so the dates are ignored then.</summary>
    private HistoryQuery BuildQuery(long? before)
    {
        var byTrade = HistoryTrade?.Trade is not null;
        return new(
            !byTrade && HistoryFrom is { } f ? DateOnly.FromDateTime(f) : null,
            !byTrade && HistoryTo is { } t ? DateOnly.FromDateTime(t) : null,
            Status: HistoryStatus == "All" ? null : HistoryStatus,
            Search: string.IsNullOrWhiteSpace(HistorySearch) ? null : HistorySearch.Trim(),
            Before: before, Take: 300,
            TradeId: HistoryTrade?.Id, NoTrade: HistoryTrade?.IsNoTrade == true);
    }

    [RelayCommand]
    private Task LoadHistoryAsync() => LoadHistoryPageAsync(reset: true);

    [RelayCommand]
    private Task LoadMoreHistoryAsync() => LoadHistoryPageAsync(reset: false);

    private Task LoadHistoryPageAsync(bool reset) => RunAsync(async () =>
    {
        if (_api is null) return;
        var page = await _api.HistoryAsync(BuildQuery(reset ? null : _historyCursor));
        if (reset) History.Clear();
        foreach (var i in page.Items) History.Add(i);
        _historyCursor = page.NextCursor;
        HasMoreHistory = page.NextCursor is not null;
    });

    [RelayCommand]
    private Task ExportCsvAsync() => RunAsync(async () =>
    {
        if (_api is null) return;
        var bytes = await _api.ExportCsvAsync(BuildQuery(null));
        var path = Path.Combine(_paths.ExportDir, $"{(ServerIsSimulation ? "SIMULATION_" : "")}Network_{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        await File.WriteAllBytesAsync(path, bytes);
        Ui.SelectFile(path);
    }, "CSV exported.");

    // ------------------------------------------------------------------ sessions
    public ObservableCollection<SessionAdminDto> Sessions { get; } = [];

    [RelayCommand]
    private Task RefreshSessionsAsync() => RunAsync(async () =>
    {
        if (_api is null || !IsAdministrator) return;
        Sessions.Clear();
        foreach (var s in await _api.SessionsAsync(activeOnly: true)) Sessions.Add(s);
    });

    [RelayCommand]
    private async Task ReleaseSessionAsync(SessionAdminDto? s)
    {
        if (s is null || _api is null) return;
        if (!Ui.Confirm($"Release the session of operator {s.OperatorNumber} – {s.OperatorName}?\n\nThe device is signed out immediately; the operator can then log in on another device.")) return;
        await RunAsync(() => _api.RevokeSessionAsync(s.Id), "Session released.");
        await RefreshSessionsAsync();
        await RefreshOperatorsAsync();
    }

    // ------------------------------------------------------------------ operators & PINs
    public ObservableCollection<OperatorAdminDto> Operators { get; } = [];

    [RelayCommand]
    private Task RefreshOperatorsAsync() => RunAsync(async () =>
    {
        if (_api is null || !IsAdministrator) return;
        Operators.Clear();
        foreach (var o in await _api.OperatorsAsync()) Operators.Add(o);
    });

    [RelayCommand]
    private async Task ResetPinAsync(OperatorAdminDto? o)
    {
        if (o is null || _api is null) return;
        if (!Ui.Confirm($"Issue a new PIN for {o.OperatorNumber} – {o.Name}?\n\nThe old PIN stops working and any logged-in session is ended.")) return;
        PinIssuedDto? pin = null;
        await RunAsync(async () => pin = await _api.IssuePinAsync(o.Id));
        if (pin is null) return;
        // Shown once, never stored or logged by this application.
        Ui.Info($"New PIN for operator {pin.OperatorNumber} – {o.Name}:\n\n        {pin.Pin}\n\nGive it to the operator now. It cannot be shown again." +
                (pin.ExpiresAtUtc is { } e ? $"\nExpires {e.ToLocalTime():yyyy-MM-dd HH:mm}." : ""));
        await RefreshOperatorsAsync();
        await RefreshSessionsAsync();
    }

    [RelayCommand]
    private async Task ForceLogoutAsync(OperatorAdminDto? o)
    {
        if (o is null || _api is null) return;
        if (!Ui.Confirm($"Log {o.OperatorNumber} – {o.Name} out of their device now?")) return;
        await RunAsync(() => _api.ForceLogoutAsync(o.Id), "Operator logged out.");
        await RefreshOperatorsAsync();
        await RefreshSessionsAsync();
    }

    [RelayCommand]
    private async Task UnlockAsync(OperatorAdminDto? o)
    {
        if (o is null || _api is null) return;
        await RunAsync(() => _api.UnlockAsync(o.Id), "Unlocked.");
        await RefreshOperatorsAsync();
    }

    // ------------------------------------------------------------------ persistence of the connection target (never the password)
    private sealed record ConnectionSettings(string ServerUrl, string UserName, string? CertificateThumbprint);

    private void LoadConnectionSettings()
    {
        try
        {
            if (!File.Exists(_settingsFile)) return;
            var s = JsonSerializer.Deserialize<ConnectionSettings>(File.ReadAllText(_settingsFile));
            if (s is null) return;
            ServerUrl = s.ServerUrl;
            UserName = s.UserName;
            CertificateThumbprint = s.CertificateThumbprint ?? "";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Network dashboard settings unreadable; using defaults");
        }
    }

    private void SaveConnectionSettings()
    {
        try
        {
            File.WriteAllText(_settingsFile, JsonSerializer.Serialize(new ConnectionSettings(ServerUrl.Trim(), UserName.Trim(), string.IsNullOrWhiteSpace(CertificateThumbprint) ? null : CertificateThumbprint.Trim())));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not save network dashboard settings");
        }
    }

    public void Dispose()
    {
        _kpiTimer.Stop();
        _pollTimer.Stop();
        _ = DisconnectCoreAsync();
    }
}

/// <summary>One pending row of the network queue.</summary>
public sealed partial class NetworkQueueRow(QueueItemDto item) : ObservableObject
{
    public QueueItemDto Item { get; } = item;
    public long Sequence => Item.Sequence;
    public string OperatorNumber => Item.OperatorNumber;
    public string OperatorName => Item.OperatorName;
    public string Room => Item.Room;
    public int Quantity => Item.Quantity;
    public string Date => Item.CommittedAtUtc.ToLocalTime().ToString("yyyy-MM-dd");
    public string Time => Item.CommittedAtUtc.ToLocalTime().ToString("HH:mm:ss");
    public string StatusText => Item.Status;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isNew;
    [ObservableProperty] private bool _isSelected;
}

/// <summary>A choice in the trade selectors: one trade, "entries without trade", or (history only) all entries.</summary>
public sealed record NetworkTradeOption(string Label, TradeDto? Trade, bool IsNoTrade = false, bool IsAll = false)
{
    public static readonly NetworkTradeOption NoTrade = new("Entries without trade", null, IsNoTrade: true);
    public static readonly NetworkTradeOption All = new("All trades", null, IsAll: true);
    public static NetworkTradeOption Of(TradeDto t) => new($"#{t.Id} {t.Name} – {t.Status}", t);

    /// <summary>The trade filter sent to the server: the trade id, or null for entries without trade.</summary>
    public int? Id => Trade?.Id;

    public bool Same(NetworkTradeOption other) => IsAll == other.IsAll && IsNoTrade == other.IsNoTrade && Id == other.Id;
    public override string ToString() => Label;
}
