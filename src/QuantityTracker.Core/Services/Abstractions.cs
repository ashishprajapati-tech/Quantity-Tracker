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
    /// <summary>Shows the Reject buttons next to Accept (dashboards). Off: entries can only be accepted.</summary>
    public bool RejectEnabled { get; init; }
    /// <summary>The fields shown on the New Trade form, in order.</summary>
    public IReadOnlyList<TradeFieldDefinition> TradeFields { get; init; } = [];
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
}

public sealed record SubmissionTotals(
    int PendingCount, long PendingQuantity,
    int SubmittedCount, long SubmittedQuantity,
    int ProcessedCount, long ProcessedQuantity);

public sealed record DeviceStat(int DeviceId, int Count, long Quantity);

public interface ISubmissionRepository
{
    /// <summary>Idempotent on SubmissionGuid. Snapshots operator/device/location inside the same transaction.</summary>
    Task<CreateSubmissionResult> CreateAsync(NewSubmission submission, CancellationToken ct = default);
    Task<bool> MarkDoneAsync(long id, string user, DateTime processedAtUtc, CancellationToken ct = default);
    /// <summary>Accepts (Done) or rejects the given entries. Only Pending entries change; returns the ones that changed.</summary>
    Task<IReadOnlyList<Submission>> ProcessAsync(IReadOnlyCollection<long> ids, SubmissionStatus status, string user, DateTime processedAtUtc, CancellationToken ct = default);
    /// <summary>
    /// Accepts or rejects every Pending entry of one trade (null = entries without a trade) whose FCFS sequence is at most
    /// <paramref name="upToSequence"/>: the entries the administrator saw, never one that arrived after the click.
    /// </summary>
    Task<IReadOnlyList<Submission>> ProcessTradeAsync(int? tradeId, long upToSequence, SubmissionStatus status, string user, DateTime processedAtUtc, CancellationToken ct = default);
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
    Task<bool> MarkDoneAsync(long submissionId, CancellationToken ct = default);
    /// <summary>Accept (Done) or Reject the given entries; Pending ones only. Returns how many changed.</summary>
    Task<int> ProcessAsync(IReadOnlyCollection<long> ids, SubmissionStatus status, CancellationToken ct = default);
    /// <summary>Accept or Reject every Pending entry of a trade up to <paramref name="upToSequence"/> (see <see cref="ISubmissionRepository.ProcessTradeAsync"/>).</summary>
    Task<int> ProcessTradeAsync(int? tradeId, long upToSequence, SubmissionStatus status, CancellationToken ct = default);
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

public sealed record TradeTotals(
    int Entries, long Quantity,
    int PendingCount, long PendingQuantity,
    int AcceptedCount, long AcceptedQuantity,
    int RejectedCount, long RejectedQuantity)
{
    public static readonly TradeTotals Empty = new(0, 0, 0, 0, 0, 0, 0, 0);
}

public sealed record TradeSummary(Trade Trade, TradeTotals Totals);

/// <summary>The trade form: a name and the values of the custom fields, keyed by field label.</summary>
public sealed record TradeInput(string? Name, IReadOnlyDictionary<string, string?> Values);

/// <summary>
/// Trades: created as Draft, then Started (only one Running at a time) and Ended by the administrator. Every change is
/// audited. Shared by the desktop application and the central server.
/// </summary>
public interface ITradeService
{
    Task<IReadOnlyList<TradeSummary>> GetAllAsync(CancellationToken ct = default);
    Task<Trade?> GetAsync(int id, CancellationToken ct = default);
    Task<Trade?> GetRunningAsync(CancellationToken ct = default);
    Task<Trade> CreateAsync(TradeInput input, string user, CancellationToken ct = default);
    /// <summary>Changes the name and field values (Draft or Running trades).</summary>
    Task<Trade> UpdateAsync(int id, TradeInput input, string user, CancellationToken ct = default);
    /// <summary>Deletes a Draft trade (it never had entries).</summary>
    Task DeleteAsync(int id, string user, CancellationToken ct = default);
    /// <summary>Starts a Draft trade. Refused while another trade is Running.</summary>
    Task<Trade> StartAsync(int id, string user, CancellationToken ct = default);
    /// <summary>Ends a Running trade. Never blocked by Pending entries (they can be accepted later).</summary>
    Task<Trade> CloseAsync(int id, string user, CancellationToken ct = default);
    /// <summary>Totals of one trade; null = entries recorded before trades existed.</summary>
    Task<TradeTotals> GetTotalsAsync(int? tradeId, CancellationToken ct = default);
    /// <summary>Raised after a trade is created, changed, started, ended or deleted.</summary>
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
    /// <summary>One row per trade with its field values and totals.</summary>
    TradeWise,
}

/// <param name="TradeId">Only entries of this trade (the period is then ignored).</param>
/// <param name="WithoutTrade">Only entries recorded before trades existed (the period still applies).</param>
public sealed record ReportRequest(ReportType Type, DateOnly From, DateOnly To, int? OperatorId = null, int? DeviceId = null, string? Location = null,
    int? TradeId = null, bool WithoutTrade = false);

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
