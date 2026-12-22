using QuantityTracker.Core.Devices;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Core.Services;

public interface IClock
{
    DateTime UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime UtcNow => DateTime.UtcNow;
}

/// <param name="IsSimulation">Simulation mode: virtual devices and a separate database.</param>
/// <param name="UserName">Windows user recorded as ProcessedBy / in the audit log.</param>
public sealed record RuntimeContext(bool IsSimulation, string UserName);

/// <summary>Whether this PC is registered as a station of the central server. New entries then go into the outbox.</summary>
public interface IStationMode
{
    bool IsStation { get; }
}

/// <summary>A PC that is not a station (the default, and in tests).</summary>
public sealed class StandaloneMode : IStationMode
{
    public bool IsStation => false;
}

// ---------------------------------------------------------------- Settings

public sealed record AppSettings
{
    public int MaxQuantity { get; init; } = 9999;
    public bool AllowZero { get; init; }
    /// <summary>Light, Dark or System.</summary>
    public string Theme { get; init; } = "Light";
    public bool SoundsEnabled { get; init; } = true;
    /// <summary>Done submissions older than this many days are purged. 0 = keep forever.</summary>
    public int RetentionDays { get; init; }
    public string? CsvExportDirectory { get; init; }
    public string? BackupDirectory { get; init; }
    public bool AutoStart { get; init; }
    /// <summary>Same model, different serial in a UsbPort-bound registration's port: restore mapping automatically.</summary>
    public bool AutoAcceptSamePortReplacement { get; init; } = true;
    /// <summary>How new trades are named.</summary>
    public TradeNaming TradeNaming { get; init; } = new();
    /// <summary>The side menu is collapsed to icons.</summary>
    public bool NavCollapsed { get; init; }
}

public interface ISettingsService
{
    AppSettings Current { get; }
    Task LoadAsync(CancellationToken ct = default);
    Task SaveAsync(AppSettings settings, CancellationToken ct = default);
    event Action<AppSettings>? Changed;
}

/// <summary>Non-persistent settings, for tests.</summary>
public sealed class InMemorySettingsService(AppSettings? initial = null) : ISettingsService
{
    public AppSettings Current { get; private set; } = initial ?? new AppSettings();
    public event Action<AppSettings>? Changed;
    public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        Current = settings;
        Changed?.Invoke(settings);
        return Task.CompletedTask;
    }
}

// ---------------------------------------------------------------- Repositories

public sealed record NewSubmission(Guid SubmissionGuid, int DeviceId, int Quantity, DateTime SubmittedAtUtc, string Source);

public sealed record CreateSubmissionResult(Submission Submission, bool WasDuplicate);

public sealed record SubmissionQuery
{
    public SubmissionStatus? Status { get; init; }
    public DateTime? FromUtc { get; init; }
    public DateTime? ToUtcExclusive { get; init; }
    public int? OperatorId { get; init; }
    public int? DeviceId { get; init; }
    public string? Location { get; init; }
    public string? Search { get; init; }
    public long? BeforeId { get; init; }
    public int Take { get; init; } = 1000;
    /// <summary>Only entries of this trade.</summary>
    public int? TradeId { get; init; }
    /// <summary>Only entries recorded before trades existed (no trade). Ignored when <see cref="TradeId"/> is set.</summary>
    public bool WithoutTrade { get; init; }
    /// <summary>Only entries of these trades (trade report export).</summary>
    public IReadOnlyCollection<int>? TradeIds { get; init; }
}

public sealed record SubmissionTotals(
    int PendingCount, long PendingQuantity,
    int SubmittedCount, long SubmittedQuantity,
    int ProcessedCount, long ProcessedQuantity);

public sealed record DeviceStat(int DeviceId, int Count, long Quantity);

public interface ISubmissionRepository
{
    /// <summary>Idempotent on SubmissionGuid. Snapshots operator/device/location inside the same transaction.
    /// The entry is recorded in the open trade (one is opened if none exists).</summary>
    Task<CreateSubmissionResult> CreateAsync(NewSubmission submission, CancellationToken ct = default);
    Task<IReadOnlyList<Submission>> QueryAsync(SubmissionQuery query, CancellationToken ct = default);
    Task<SubmissionTotals> GetTotalsAsync(DateTime? fromUtc, DateTime? toUtcExclusive, CancellationToken ct = default);
    Task<IReadOnlyList<DeviceStat>> GetDeviceStatsAsync(DateTime? fromUtc, DateTime? toUtcExclusive, CancellationToken ct = default);
}

public interface IDeviceRepository
{
    Task<IReadOnlyList<Device>> GetAllAsync(bool includeRetired = false, CancellationToken ct = default);
    Task<Device> AddAsync(Device device, int? operatorId, string user, CancellationToken ct = default);
    Task UpdateLabelsAsync(int deviceId, string logicalDeviceId, string? friendlyName, string? location, string? hubLabel, string? portLabel, BindingMode bindingMode, string user, CancellationToken ct = default);
    Task AssignOperatorAsync(int deviceId, int? operatorId, string user, CancellationToken ct = default);
    Task UpdateIdentityAsync(int deviceId, HardwareIdentity identity, DeviceEventType? eventType, string? details, CancellationToken ct = default);
    Task SetConnectionStatusAsync(int deviceId, ConnectionStatus status, DateTime atUtc, string? details, CancellationToken ct = default);
    Task RetireAsync(int deviceId, string user, CancellationToken ct = default);
    Task AddEventAsync(int? deviceId, DeviceEventType type, string? details, CancellationToken ct = default);
    Task<IReadOnlyList<DeviceEvent>> GetRecentEventsAsync(int take, int? deviceId = null, CancellationToken ct = default);
    Task<IReadOnlyList<DeviceAssignment>> GetAssignmentHistoryAsync(int? deviceId, int? operatorId, CancellationToken ct = default);
}

// ---------------------------------------------------------------- Services

public enum SubmissionOutcomeKind
{
    Saved,
    AlreadySaved,
    Rejected,
    Failed,
}

public sealed record SubmissionOutcome(SubmissionOutcomeKind Kind, Submission? Submission, string? Error)
{
    public bool IsPersisted => Kind is SubmissionOutcomeKind.Saved or SubmissionOutcomeKind.AlreadySaved;
}

public interface ISubmissionService
{
    Task<SubmissionOutcome> SubmitAsync(int deviceId, int quantity, Guid submissionGuid, DateTime submittedAtUtc, CancellationToken ct = default);
    Task RecordRejectionAsync(int deviceId, string text, string reason, CancellationToken ct = default);
}

public sealed record OperatorSummary(Operator Operator, int? DeviceId, string? DeviceLogicalId, int TotalEntries, long TotalQuantity, long PendingQuantity);

public interface IOperatorService
{
    Task<IReadOnlyList<OperatorSummary>> GetOperatorsAsync(bool includeInactive = true, CancellationToken ct = default);
    Task<Operator> AddAsync(string employeeCode, string name, string location, CancellationToken ct = default);
    Task UpdateAsync(int id, string employeeCode, string name, string location, CancellationToken ct = default);
    Task SetActiveAsync(int id, bool active, CancellationToken ct = default);
    /// <summary>Assigns (or with null, unassigns) a device. Any previous holder of either side is unassigned and history is recorded.</summary>
    Task AssignDeviceAsync(int operatorId, int? deviceId, CancellationToken ct = default);
}

// ---------------------------------------------------------------- Trades

public sealed record TradeTotals(int Entries, long Quantity)
{
    public static readonly TradeTotals Empty = new(0, 0);
}

public sealed record TradeSummary(Trade Trade, TradeTotals Totals);

/// <summary>One operator's (numpad's) share of a trade.</summary>
public sealed record OperatorTradeTotal(int? OperatorId, string Operator, string Device, int Entries, long Quantity);

/// <summary>The trade that was submitted and the trade that was opened in its place (same transaction).</summary>
public sealed record SubmitResult(Trade Submitted, Trade Opened, TradeTotals Totals);

/// <summary>Trade report filters. Dates are local and apply to the submit time; the open trade counts as today.</summary>
public sealed record TradeQuery
{
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
    /// <summary>Part of the trade name, or a trade number.</summary>
    public string? Name { get; init; }
    /// <summary>Only trades with entries of this operator; totals then count only those entries.</summary>
    public int? OperatorId { get; init; }
    /// <summary>Only trades with entries from this numpad; totals then count only those entries.</summary>
    public int? DeviceId { get; init; }
    public string? SubmittedBy { get; init; }
    public int Take { get; init; } = 2000;
}

/// <summary>
/// Trades: exactly one is open and receives every numpad entry. Submit accepts its entries, records the time and user,
/// and opens the next trade (named from Settings → Trade naming), all in one transaction. Every change is audited.
/// </summary>
public interface ITradeService
{
    /// <summary>The open trade; one is opened (and named) when there is none.</summary>
    Task<Trade> GetOpenAsync(CancellationToken ct = default);
    Task<Trade?> GetAsync(int id, CancellationToken ct = default);
    /// <summary>The most recently submitted trade, if any.</summary>
    Task<Trade?> GetLastSubmittedAsync(CancellationToken ct = default);
    /// <summary>
    /// Submits trade <paramref name="tradeId"/> if it is still the open trade. Returns null when it is not (a second click
    /// after the first already submitted it). Refused when the trade has no entries.
    /// </summary>
    Task<SubmitResult?> SubmitAsync(int tradeId, string user, CancellationToken ct = default);
    Task<TradeTotals> GetTotalsAsync(int tradeId, CancellationToken ct = default);
    Task<IReadOnlyList<OperatorTradeTotal>> GetOperatorTotalsAsync(int tradeId, CancellationToken ct = default);
    /// <summary>Trades for the report, newest first, with totals (narrowed to the operator/numpad filter when set).</summary>
    Task<IReadOnlyList<TradeSummary>> QueryAsync(TradeQuery query, CancellationToken ct = default);
    /// <summary>Everyone who has submitted a trade (report filter).</summary>
    Task<IReadOnlyList<string>> GetSubmittersAsync(CancellationToken ct = default);
    /// <summary>Raised after a trade is opened or submitted.</summary>
    event Action<Trade>? Changed;
}

public enum ReportType
{
    OperatorWise,
    DeviceWise,
    RoomWise,
    DateWise,
    PendingVsProcessed,
    DailySummary,
}

public sealed record ReportRequest(ReportType Type, DateOnly From, DateOnly To, int? OperatorId = null, int? DeviceId = null, string? Location = null);

public sealed record ReportResult(string Title, IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows, string Notes);

public interface IReportingService
{
    Task<ReportResult> GenerateAsync(ReportRequest request, CancellationToken ct = default);
}

public sealed record DeviceRegistrationRequest(
    string LogicalDeviceId,
    string? FriendlyName,
    int? OperatorId,
    string? Location,
    string? HubLabel,
    string? PortLabel,
    BindingMode? BindingMode);

public sealed record RegisteredDeviceState(Device Device, ConnectionStatus Status, string? Reason, string? PhysicalKey);

public sealed record RouteResult(HardwareIdentity? Identity, MatchDecision? Decision, int? DeviceId, string? LogicalDeviceId)
{
    public static readonly RouteResult Unknown = new(null, null, null, null);

    public string OutcomeText => Decision is null ? "Unknown device"
        : Decision.Outcome == MatchOutcome.Matched ? $"→ {LogicalDeviceId}"
        : Decision.Outcome.ToString();
}

public interface IDeviceMappingService
{
    Task InitializeAsync(CancellationToken ct = default);
    Task ReloadAsync(CancellationToken ct = default);

    /// <summary>Called for every key event. Resolves unknown handles on demand.</summary>
    RouteResult Route(nint deviceHandle);

    void OnDeviceArrived(nint deviceHandle);
    void OnDeviceRemoved(nint deviceHandle);
    /// <summary>Compares the known handle set with Windows' current device list (guards against missed notifications).</summary>
    void Reconcile();

    IReadOnlyList<RegisteredDeviceState> GetRegisteredStates();
    IReadOnlyList<MatchDecision> GetPhysicalDevices();
    IReadOnlyList<HardwareIdentity> GetInterfaces();

    Task<Device> RegisterAsync(string physicalKey, DeviceRegistrationRequest request, CancellationToken ct = default);
    Task UpdateRegistrationAsync(int deviceId, DeviceRegistrationRequest request, CancellationToken ct = default);
    /// <summary>Administrator confirmation: bind a registration to the given connected physical device.</summary>
    Task RebindAsync(int deviceId, string physicalKey, CancellationToken ct = default);
    Task RetireAsync(int deviceId, CancellationToken ct = default);

    /// <summary>Raised (outside internal locks) when a registered device changes connection status: (deviceId, old, new).</summary>
    event Action<int, ConnectionStatus, ConnectionStatus>? DeviceStatusChanged;
}
