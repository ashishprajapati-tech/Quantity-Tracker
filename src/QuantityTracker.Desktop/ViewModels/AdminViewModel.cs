using System.Collections.ObjectModel;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantityTracker.CentralClient;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Desktop.Services;
using QuantityTracker.Infrastructure.Central;
using Serilog;

namespace QuantityTracker.Desktop.ViewModels;

/// <summary>One room on the live board, ready to show.</summary>
public sealed record AdminRoomRow(BoardRoom Room)
{
    public string Name => Room.Name;
    public bool Online => Room.Online;
    public string Status => Room.Stations == 0 ? "No PCs" : Room.Online ? "Online" : "OFFLINE";
    public string Waiting => Room.Pending == 0 ? "" : $"{Room.Pending:N0} waiting";
    public string Count => Room.InScope ? Room.Count.ToString("N0") : "–";
    public string Quantity => Room.InScope ? Room.Quantity.ToString("N0") : "in Other rooms";
}

/// <summary>One entry on the live board. Times are shown in this PC's time zone (the viewer's zone).</summary>
public sealed record AdminEntryRow(LiveEntry Entry, string Room)
{
    public long Sequence => Entry.Sequence;
    public string Typed => Entry.TypedAtUtc is { } t ? t.ToLocalTime().ToString("HH:mm:ss.ffffff") : "";
    public string Arrived => Entry.ArrivedAtUtc.ToLocalTime().ToString("HH:mm:ss.ffffff");
    public string? Numpad => Entry.NumpadId;
    public string? Operator => Entry.OperatorName;
    public int Quantity => Entry.Quantity;
    public string Late => Entry.Late ? "Late" : "";
}

public sealed record AdminRoomSetupRow(RoomView Room, string Region, string Group, string Pending)
{
    public int Id => Room.Id;
    public string Name => Room.Name;
    public string Status => Room.Status.ToString();
}

public sealed record AdminStationRow(StationView Station, string Room)
{
    public string PcName => Station.PcName;
    public string Status => Station.Status == StationStatus.Revoked ? "Revoked" : Station.Online ? "Online" : "Offline";
    public string LastSeen => Station.LastSeenUtc?.ToLocalTime().ToString("dd MMM HH:mm:ss") ?? "never";
    public string Registered => $"{Station.CreatedAtUtc.ToLocalTime():dd MMM yyyy HH:mm} by {Station.RegisteredBy}";
}

public sealed record AdminReportRow(ReportRow Row)
{
    public string Source => Row.Source;
    public long? Sequence => Row.Sequence;
    public string? Trade => Row.Trade;
    public string Region => Row.Region;
    public string Room => Row.Room;
    public string? Pc => Row.StationPc;
    public string Numpad => Row.NumpadId;
    public string Operator => Row.OperatorName;
    public int Quantity => Row.Quantity;
    public string Typed => Row.TypedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.ffffff");
    public string Arrived => Row.ArrivedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.ffffff") ?? "";
    public string Late => Row.Late ? "Late" : "";
    public string Status => Row.Status;
}

public sealed record AdminAuditRow(AuditView Audit)
{
    public string At => Audit.AtUtc.ToLocalTime().ToString("dd MMM yyyy HH:mm:ss.ffffff");
    public string Actor => Audit.Actor;
    public string Action => Audit.Action;
    public string Target => Audit.Target;
    public string Change => string.Join(" → ", new[] { Audit.Before, Audit.After }.Where(x => !string.IsNullOrEmpty(x)));
    public string? Pc => Audit.Pc;
}

/// <summary>
/// Central admin (QTC-CR-003 WP08): sign in with Google, pick where to work, watch the live trade of a trade group (one total,
/// rooms online or offline, entries), Submit or override, and set up regions, rooms, trade groups, admins and station PCs.
/// The server decides who sees and controls what; this page shows what it is given.
/// </summary>
public sealed partial class AdminViewModel : PageViewModel
{
    public static readonly string[] Zones = ["Asia/Kolkata", "Asia/Colombo", "Asia/Dubai", "UTC"];

    private readonly AdminConnectionStore _store;
    private AdminSession? _session;
    private LiveWatcher? _live;
    private CentralApi? _api;
    private List<RegionView> _regions = [];
    private List<RoomView> _rooms = [];
    private List<TradeGroupView> _groups = [];
    private MeView? _me;

    public AdminViewModel(AdminConnectionStore store)
    {
        _store = store;
        if (store.Current is { } c)
        {
            ServerUrl = c.ServerUrl;
            ClientId = c.ClientId;
            HasSavedSecret = c.ProtectedClientSecret is not null;
        }
    }

    public override string Title => "Central admin";
    public override string Icon => "\uE7EF"; // admin

    // ---------- sign-in ----------

    [ObservableProperty] private string _serverUrl = "https://";
    [ObservableProperty] private string _clientId = "";
    [ObservableProperty] private string _clientSecret = "";
    [ObservableProperty] private bool _hasSavedSecret;
    [ObservableProperty] private bool _isSignedIn;
    [ObservableProperty] private string _signedInText = "";
    [ObservableProperty] private bool _isGlobal;
    [ObservableProperty] private bool _canSetUp;
    [ObservableProperty] private int _selectedTab;

    [RelayCommand]
    private Task SignIn() => CallAsync(async () =>
    {
        var config = _store.Save(ServerUrl, ClientId, string.IsNullOrEmpty(ClientSecret) ? null : ClientSecret);
        ClientSecret = "";
        HasSavedSecret = config.ProtectedClientSecret is not null;
        var server = new Uri(config.ServerUrl);
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var google = new GoogleOidcClient(OidcSettings.Google(config.ClientId, _store.ClientSecret), new SystemBrowser(), http);
        var session = new AdminSession(server, google, http, TimeProvider.System) { PcName = Environment.MachineName };
        StatusMessage = "Finish signing in with Google in your browser…";
        var me = await session.SignInAsync();
        session.SignedOut += reason => Ui.Post(() => { _ = EndAsync(); Ui.Warn(reason); });
        _session = session;
        _api = CentralApi.For(session);
        _live = new LiveWatcher(server, session.GetAccessTokenAsync);
        _live.Changed += v => Ui.Post(() => Show(v));
        _live.ConnectionChanged += up => Ui.Post(() => ConnectionText = up ? "Live" : "Reconnecting…");
        _live.Failed += e => Log.Warning(e, "Central admin: live update failed");
        await _live.StartAsync();

        IsSignedIn = true;
        IsGlobal = me.Role == "Global";
        CanSetUp = me.Role != "Room";
        SignedInText = $"{me.Name} ({me.Email}) · {RoleText(me.Role)} · {config.ServerUrl}";
        await LoadSetupAsync();
        if (WorkPicker.Default(_me!, _groups, _rooms, _regions) is { } first) SelectedChoice = Choices.FirstOrDefault(c => c.Group.Id == first.Group.Id);
    }, "Signed in.");

    [RelayCommand]
    private Task SignOut() => CallAsync(EndAsync);

    private async Task EndAsync()
    {
        if (_live is not null) await _live.DisposeAsync();
        if (_session is not null) await _session.DisposeAsync();
        _live = null;
        _session = null;
        _api = null;
        IsSignedIn = false;
        SignedInText = "";
        Board = null;
        Choices.Clear();
        RoomRows.Clear();
        EntryRows.Clear();
    }

    private static string RoleText(string role) => role switch
    {
        "Global" => "Global admin",
        "Region" => "Region admin",
        _ => "Room admin",
    };

    // ---------- live trade ----------

    public ObservableCollection<WorkChoice> Choices { get; } = [];
    public ObservableCollection<AdminRoomRow> RoomRows { get; } = [];
    public ObservableCollection<AdminEntryRow> EntryRows { get; } = [];

    [ObservableProperty] private WorkChoice? _selectedChoice;
    [ObservableProperty] private BoardView? _board;
    [ObservableProperty] private string _connectionText = "";
    [ObservableProperty] private string _tradeName = "";
    [ObservableProperty] private string _openedText = "";
    [ObservableProperty] private string _totalQuantity = "0";
    [ObservableProperty] private string _totalText = "";
    [ObservableProperty] private string _controlText = "";
    [ObservableProperty] private bool _canSubmit;
    [ObservableProperty] private bool _isBlocked;
    [ObservableProperty] private string _blockedText = "";
    [ObservableProperty] private string _overrideReason = "";
    [ObservableProperty] private string? _lastSubmittedText;

    partial void OnSelectedChoiceChanged(WorkChoice? value)
    {
        if (value is null || _live is null || value.Group.Id == _live.WatchingTradeGroupId) return; // same group: keep watching
        _ = CallAsync(async () => Show(await _live.WatchAsync(value.Group.Id)));
    }

    private void Show(BoardView v)
    {
        if (SelectedChoice?.Group.Id != v.TradeGroupId) return;
        Board = v;
        TradeName = v.OpenTrade?.Name ?? "No open trade";
        OpenedText = v.OpenTrade is { } t ? $"Opened {t.OpenedAtUtc.ToLocalTime():dd MMM yyyy HH:mm:ss} (your time) · {HomeTime(t.OpenedAtUtc, v.HomeTimeZoneId)}" : "";
        TotalQuantity = v.Total.Quantity.ToString("N0");
        TotalText = $"{v.Total.Count:N0} entries · your rooms {v.Mine.Quantity:N0} ({v.Mine.Count:N0}) · other rooms {v.Other.Quantity:N0} ({v.Other.Count:N0})";
        CanSubmit = v.CanControl && v.OpenTrade is not null;
        var offline = v.OfflineRooms;
        IsBlocked = offline.Count > 0;
        BlockedText = offline.Count == 0 ? ""
            : $"Submit is blocked: {string.Join(", ", offline)} {(offline.Count == 1 ? "is" : "are")} offline. Their entries may still be on their PCs." +
              (IsGlobal ? " As global admin you can submit anyway with a reason." : " Only the global admin can override.");
        ControlText = v.CanControl ? "You control this trade group." : "View only: another admin presses Submit for this trade group.";
        LastSubmittedText = v.LastSubmitted is { } s
            ? $"Last submitted: {s.Name} by {s.SubmittedBy} at {s.SubmittedAtUtc.ToLocalTime():HH:mm:ss.ffffff} · {s.Quantity:N0} ({s.Count:N0} entries)" +
              (s.OverrideReason is { } why ? $" · override: {why}" : "")
            : null;

        RoomRows.Clear();
        foreach (var r in v.Rooms) RoomRows.Add(new AdminRoomRow(r));
        var names = v.Rooms.ToDictionary(r => r.RoomId, r => r.Name);
        EntryRows.Clear();
        foreach (var e in v.Recent) EntryRows.Add(new AdminEntryRow(e, e.RoomId is { } id && names.TryGetValue(id, out var n) ? n : ""));
    }

    private static string HomeTime(DateTime utc, string zone)
    {
        try
        {
            return $"{TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.FindSystemTimeZoneById(zone)):HH:mm:ss} {zone}";
        }
        catch (TimeZoneNotFoundException)
        {
            return zone;
        }
    }

    [RelayCommand]
    private Task Submit() => SubmitCoreAsync(null);

    [RelayCommand]
    private Task SubmitOverride()
    {
        if (OverrideReason.Trim().Length < 10)
        {
            Ui.Warn("Write a reason of at least 10 characters. It is kept in the audit log.");
            return Task.CompletedTask;
        }
        return SubmitCoreAsync(OverrideReason.Trim());
    }

    private Task SubmitCoreAsync(string? reason) => CallAsync(async () =>
    {
        if (_api is null || Board is not { OpenTrade: { } trade } b) return;
        var result = await _api.SubmitAsync(b.TradeGroupId, trade.Id, reason);
        OverrideReason = "";
        Sounds.Submitted();
        StatusMessage = $"Submitted {result.Submitted.Name}: {result.Submitted.Quantity:N0} ({result.Submitted.Count:N0} entries). {result.OpenTrade.Name} is open.";
    });

    // ---------- set-up ----------

    public ObservableCollection<RegionView> Regions { get; } = [];
    public ObservableCollection<AdminRoomSetupRow> Rooms { get; } = [];
    public ObservableCollection<TradeGroupView> Groups { get; } = [];
    public ObservableCollection<UserView> Users { get; } = [];
    public ObservableCollection<AdminStationRow> Stations { get; } = [];
    public ObservableCollection<AdminAuditRow> Audit { get; } = [];
    public TradeGroupScope[] Scopes { get; } = Enum.GetValues<TradeGroupScope>();
    public Role[] Roles { get; } = Enum.GetValues<Role>();

    [ObservableProperty] private string _newRegionName = "";
    [ObservableProperty] private string _newRegionCountry = "";
    [ObservableProperty] private string _newRegionZone = "Asia/Kolkata";
    [ObservableProperty] private RegionView? _newRoomRegion;
    [ObservableProperty] private string _newRoomName = "";
    [ObservableProperty] private AdminRoomSetupRow? _selectedRoom;
    [ObservableProperty] private TradeGroupView? _assignGroup;
    [ObservableProperty] private string? _codeText;
    [ObservableProperty] private string _newGroupName = "";
    [ObservableProperty] private TradeGroupScope _newGroupScope = TradeGroupScope.Region;
    [ObservableProperty] private RegionView? _newGroupRegion;
    [ObservableProperty] private AdminRoomSetupRow? _newGroupRoom;
    [ObservableProperty] private string _newUserEmail = "";
    [ObservableProperty] private string _newUserName = "";
    [ObservableProperty] private Role _newUserRole = Role.Room;
    [ObservableProperty] private RegionView? _newUserRegion;
    [ObservableProperty] private AdminRoomSetupRow? _newUserRoom;
    [ObservableProperty] private UserView? _selectedUser;
    [ObservableProperty] private AdminStationRow? _selectedStation;

    [RelayCommand]
    private Task Refresh() => CallAsync(LoadSetupAsync);

    private async Task LoadSetupAsync()
    {
        if (_api is null) return;
        _me = await _api.MeAsync();
        _regions = await _api.RegionsAsync();
        _rooms = await _api.RoomsAsync();
        _groups = await _api.TradeGroupsAsync();
        var users = CanSetUp ? await _api.UsersAsync() : [];
        var stations = CanSetUp ? await _api.StationsAsync() : [];

        var regionNames = _regions.ToDictionary(r => r.Id, r => r.Name);
        var groupNames = _groups.ToDictionary(g => g.Id, g => g.Name);
        var roomNames = _rooms.ToDictionary(r => r.Id, r => r.Name);
        Reset(Regions, _regions);
        Reset(Rooms, _rooms.Select(r => new AdminRoomSetupRow(r, regionNames.GetValueOrDefault(r.RegionId, "?"),
            r.TradeGroupId is { } g ? groupNames.GetValueOrDefault(g, "?") : "none",
            r.PendingTradeGroupId is { } p ? $"moves to {groupNames.GetValueOrDefault(p, "?")} at next Submit" : "")));
        Reset(Groups, _groups);
        FillReportGroups();
        Reset(Users, users);
        Reset(Stations, stations.Select(s => new AdminStationRow(s, roomNames.GetValueOrDefault(s.RoomId, "?"))));

        var keep = SelectedChoice?.Group.Id;
        Choices.Clear();
        foreach (var c in WorkPicker.Choices(_me, _groups, _rooms, _regions)) Choices.Add(c);
        if (keep is { } k && Choices.FirstOrDefault(c => c.Group.Id == k) is { } again) SelectedChoice = again;
    }

    private static void Reset<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var i in items) target.Add(i);
    }

    [RelayCommand]
    private Task AddRegion() => CallAsync(async () =>
    {
        await _api!.CreateRegionAsync(new RegionInput(NewRegionName.Trim(), NewRegionCountry.Trim(), NewRegionZone.Trim()));
        NewRegionName = NewRegionCountry = "";
        await LoadSetupAsync();
    }, "Region added.");

    [RelayCommand]
    private Task AddRoom() => CallAsync(async () =>
    {
        if (NewRoomRegion is null) throw new DomainValidationException("Pick the room's region.");
        await _api!.CreateRoomAsync(new RoomInput(NewRoomRegion.Id, NewRoomName.Trim()));
        NewRoomName = "";
        await LoadSetupAsync();
    }, "Room added.");

    [RelayCommand]
    private Task AssignRoom() => CallAsync(async () =>
    {
        if (SelectedRoom is null || AssignGroup is null) throw new DomainValidationException("Pick a room and the trade group it should join.");
        var r = await _api!.AssignRoomAsync(SelectedRoom.Id, AssignGroup.Id);
        await LoadSetupAsync();
        StatusMessage = r.Outcome switch
        {
            "pending" => $"{SelectedRoom?.Name ?? "The room"} joins {AssignGroup?.Name} when its current trade is submitted.",
            "already-member" => "The room is already in that trade group.",
            _ => "Done.",
        };
    });

    [RelayCommand]
    private Task RetireRoom() => CallAsync(async () =>
    {
        if (SelectedRoom is null) throw new DomainValidationException("Pick a room.");
        if (!Ui.Confirm($"Retire room {SelectedRoom.Name}? Its PCs can no longer send entries.")) return;
        await _api!.SetRoomStatusAsync(SelectedRoom.Id, RecordStatus.Retired);
        await LoadSetupAsync();
    }, "Room retired.");

    [RelayCommand]
    private Task IssueCode() => CallAsync(async () =>
    {
        if (SelectedRoom is null) throw new DomainValidationException("Pick the room the PC sits in.");
        var code = await _api!.IssueRegistrationCodeAsync(SelectedRoom.Id);
        CodeText = $"Registration code for {SelectedRoom.Name}: {code.Code}\nType it on the PC (Multi-site page). It works once, until {code.ExpiresAtUtc.ToLocalTime():HH:mm}.";
    });

    [RelayCommand]
    private Task AddGroup() => CallAsync(async () =>
    {
        var input = new TradeGroupInput(NewGroupName.Trim(), NewGroupScope,
            NewGroupScope == TradeGroupScope.Region ? NewGroupRegion?.Id : null,
            NewGroupScope == TradeGroupScope.Room ? NewGroupRoom?.Id : null, null, null);
        await _api!.CreateTradeGroupAsync(input);
        NewGroupName = "";
        await LoadSetupAsync();
    }, "Trade group added. Its first trade is open.");

    [RelayCommand]
    private Task AddUser() => CallAsync(async () =>
    {
        await _api!.CreateUserAsync(new UserInput(NewUserEmail.Trim(), NewUserName.Trim(), NewUserRole,
            NewUserRole == Role.Region ? NewUserRegion?.Id : null, NewUserRole == Role.Room ? NewUserRoom?.Id : null));
        NewUserEmail = NewUserName = "";
        await LoadSetupAsync();
    }, "Admin added. They sign in with their Google account.");

    [RelayCommand]
    private Task RetireUser() => CallAsync(async () =>
    {
        if (SelectedUser is null) throw new DomainValidationException("Pick an admin.");
        if (!Ui.Confirm($"Remove {SelectedUser.Email} as an admin? They are signed out at once.")) return;
        await _api!.SetUserStatusAsync(SelectedUser.Id, RecordStatus.Retired);
        await LoadSetupAsync();
    }, "Admin removed.");

    [RelayCommand]
    private Task RevokeStation() => CallAsync(async () =>
    {
        if (SelectedStation is null) throw new DomainValidationException("Pick a PC.");
        if (!Ui.Confirm($"Revoke {SelectedStation.PcName}? It is disconnected at once and can no longer send entries. Entries it already sent stay.")) return;
        await _api!.RevokeStationAsync(SelectedStation.Station.Id);
        await LoadSetupAsync();
    }, "PC revoked.");

    // ---------- reports (WP09) ----------

    public ObservableCollection<Option> ReportGroups { get; } = [];
    public ObservableCollection<TradeReportRow> ReportTrades { get; } = [];
    public ObservableCollection<AdminReportRow> ReportRows { get; } = [];

    [ObservableProperty] private Option? _reportGroup;
    [ObservableProperty] private TradeReportRow? _reportTrade;
    [ObservableProperty] private DateTime? _reportFrom;
    [ObservableProperty] private DateTime? _reportTo;
    [ObservableProperty] private bool _reportImported;
    [ObservableProperty] private string _reportSummary = "";

    /// <summary>This PC's zone as an IANA name, for the CSV's local times.</summary>
    public static string LocalZone =>
        TimeZoneInfo.Local.HasIanaId ? TimeZoneInfo.Local.Id
        : TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : "UTC";

    private (int? Group, long? Trade, DateTime? From, DateTime? To) ReportFilter()
    {
        if (ReportFrom is { } f && ReportTo is { } t && t < f) throw new DomainValidationException("The 'to' date is before the 'from' date.");
        return (ReportGroup?.Id, ReportTrade?.Id,
            ReportFrom?.Date.ToUniversalTime(),
            ReportTo is { } to ? to.Date.AddDays(1).ToUniversalTime() : null); // the whole 'to' day
    }

    [RelayCommand]
    private Task ShowReport() => CallAsync(async () =>
    {
        if (ReportGroups.Count == 0) FillReportGroups();
        var (group, trade, from, to) = ReportFilter();
        Reset(ReportTrades, await _api!.ReportTradesAsync(group));
        var rows = await _api.ReportEntriesAsync(group, trade, null, from, to, ReportImported);
        Reset(ReportRows, rows.Select(r => new AdminReportRow(r)));
        ReportSummary = $"{rows.Count:N0} entries · quantity {rows.Sum(r => (long)r.Quantity):N0}" +
                        (rows.Any(r => r.Late) ? $" · {rows.Count(r => r.Late):N0} late" : "") +
                        (ReportTrade is { } t ? $" · trade {t.Name}" : "") + " · only your rooms are included";
    });

    [RelayCommand]
    private Task ExportReport() => CallAsync(async () =>
    {
        var (group, trade, from, to) = ReportFilter();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"qtc-entries-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            Filter = "CSV file (*.csv)|*.csv",
        };
        if (dialog.ShowDialog() != true) return;
        var bytes = await _api!.ReportCsvAsync(LocalZone, group, trade, null, from, to, ReportImported);
        await System.IO.File.WriteAllBytesAsync(dialog.FileName, bytes);
        Ui.SelectFile(dialog.FileName);
    }, "CSV saved.");

    [RelayCommand]
    private void ClearReportTrade() => ReportTrade = null;

    private void FillReportGroups()
    {
        var keep = ReportGroup?.Id;
        ReportGroups.Clear();
        ReportGroups.Add(new Option(null, "All trade groups"));
        foreach (var g in _groups) ReportGroups.Add(new Option(g.Id, g.Name));
        ReportGroup = ReportGroups.FirstOrDefault(o => o.Id == keep) ?? ReportGroups[0];
    }

    // ---------- audit ----------

    [RelayCommand]
    private Task LoadAudit() => CallAsync(async () => Reset(Audit, (await _api!.AuditAsync()).Select(a => new AdminAuditRow(a))));

    [RelayCommand]
    private Task MoreAudit() => CallAsync(async () =>
    {
        var before = Audit.Count == 0 ? (long?)null : Audit.Min(a => a.Audit.Id);
        foreach (var a in await _api!.AuditAsync(before)) Audit.Add(new AdminAuditRow(a));
    });

    /// <summary>Runs a server call; the server's own explanation is shown as a warning, not as a failure.</summary>
    private Task CallAsync(Func<Task> work, string? success = null) => RunAsync(async () =>
    {
        try
        {
            await work();
        }
        catch (CentralApiException e)
        {
            throw new DomainValidationException(e.BlockedRooms.Count > 0 ? BlockedText : e.Message);
        }
        catch (SignInException e)
        {
            throw new DomainValidationException(e.Message);
        }
        catch (HttpRequestException e)
        {
            throw new DomainValidationException($"The central server could not be reached: {e.Message}");
        }
    }, success);
}
