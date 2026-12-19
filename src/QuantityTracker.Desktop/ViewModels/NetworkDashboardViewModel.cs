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
/// order and sends Done / PIN / session actions through the HTTPS API. Local USB-numpad mode (the other pages) is unchanged.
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
                live.Error += ex => Log.Warning(ex, "Network dashboard: reconciliation failed");
                _live = live;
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

    // ------------------------------------------------------------------ live queue
    public ObservableCollection<NetworkQueueRow> Queue { get; } = [];
    [ObservableProperty] private string _queueCaption = "";

    /// <summary>Applies the reconciled pending view (ascending FCFS sequence) with minimal changes to the grid.</summary>
    private void SyncQueue(IReadOnlyList<QueueItemDto> items)
    {
        var wanted = items.Select(i => i.Sequence).ToHashSet();
        for (var i = Queue.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Queue[i].Sequence)) Queue.RemoveAt(i);
        var initial = Queue.Count == 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (i < Queue.Count && Queue[i].Sequence == items[i].Sequence) continue;
            Queue.Insert(i, new NetworkQueueRow(items[i]) { IsNew = !initial });
        }
        QueueCaption = $"{Queue.Count:N0} pending · qty {Queue.Sum(q => (long)q.Quantity):N0} · last sequence {_live?.LastSequence ?? 0}";
    }

    [RelayCommand]
    private async Task MarkDoneAsync(NetworkQueueRow? row)
    {
        if (row is null || _live is null) return;
        row.IsBusy = true;
        try
        {
            await _live.MarkDoneAsync(row.Item);
        }
        catch (ServerApiException ex)
        {
            row.IsBusy = false;
            Ui.Warn(ex.Message);
        }
    }

    [RelayCommand]
    private async Task ResyncAsync()
    {
        if (_live is not null) await _live.ResyncAsync();
        await RefreshKpisAsync();
    }

    // ------------------------------------------------------------------ KPIs
    [ObservableProperty] private int _activeOperators;
    [ObservableProperty] private int _registeredOperators;
    [ObservableProperty] private int _pendingCount;
    [ObservableProperty] private long _pendingQuantity;
    [ObservableProperty] private int _processedCount;
    [ObservableProperty] private long _processedQuantity;
    [ObservableProperty] private int _submittedCount;
    [ObservableProperty] private long _submittedQuantity;
    [ObservableProperty] private string _serverHealth = "";

    private async Task RefreshKpisAsync()
    {
        if (_api is null) return;
        try
        {
            var k = await _api.KpisAsync(today: true);
            ActiveOperators = k.ActiveOperators;
            RegisteredOperators = k.RegisteredOperators;
            PendingCount = k.PendingCount;
            PendingQuantity = k.PendingQuantity;
            ProcessedCount = k.ProcessedCount;
            ProcessedQuantity = k.ProcessedQuantity;
            SubmittedCount = k.SubmittedCount;
            SubmittedQuantity = k.SubmittedQuantity;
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
    public IReadOnlyList<string> Statuses { get; } = ["All", "Pending", "Done"];
    private long? _historyCursor;
    [ObservableProperty] private bool _hasMoreHistory;

    private HistoryQuery BuildQuery(long? before) => new(
        HistoryFrom is { } f ? DateOnly.FromDateTime(f) : null,
        HistoryTo is { } t ? DateOnly.FromDateTime(t) : null,
        Status: HistoryStatus == "All" ? null : HistoryStatus,
        Search: string.IsNullOrWhiteSpace(HistorySearch) ? null : HistorySearch.Trim(),
        Before: before, Take: 300);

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
}
