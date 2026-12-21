using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using QuantityTracker.Core.Devices;
using QuantityTracker.Core.Input;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Core.Simulation;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.Infrastructure.Repositories;
using QuantityTracker.Infrastructure.Services;

namespace QuantityTracker.Tests;

/// <summary>
/// Wires the real application services (same classes as the desktop app) against a temporary SQLite file
/// and the simulated keyboard source.
/// </summary>
public sealed class TestHarness : IAsyncDisposable
{
    public string DatabasePath { get; }
    public AppDbContextFactory Factory { get; private set; } = null!;
    public DbWriteQueue Queue { get; private set; } = null!;
    public AppEvents Events { get; private set; } = null!;
    public ISettingsService Settings { get; private set; } = null!;
    public DeviceRepository Devices { get; private set; } = null!;
    public ISubmissionRepository Submissions { get; private set; } = null!;
    public SubmissionRepository RealSubmissions { get; private set; } = null!;
    public OperatorService Operators { get; private set; } = null!;
    public InputBufferManager Buffers { get; private set; } = null!;
    public SubmissionService SubmissionService { get; private set; } = null!;
    public SimulatedKeyboardSource Source { get; private set; } = null!;
    public DeviceMappingService Mapping { get; private set; } = null!;
    public InputPipeline Pipeline { get; private set; } = null!;
    public ReportingService Reporting { get; private set; } = null!;
    public TradeService Trades { get; private set; } = null!;
    public List<InputNotice> Notices { get; } = [];
    public RuntimeContext Context { get; } = new(true, "tester");

    private TestHarness(string path) => DatabasePath = path;

    public static async Task<TestHarness> CreateAsync(string? existingDatabase = null, Func<ISubmissionRepository, ISubmissionRepository>? wrapSubmissions = null,
        SimulatedKeyboardSource? source = null, AppSettings? settings = null, bool startTrade = true)
    {
        var path = existingDatabase ?? Path.Combine(Path.GetTempPath(), $"qt-test-{Guid.NewGuid():N}.db");
        var h = new TestHarness(path);
        await h.StartAsync(wrapSubmissions, source ?? new SimulatedKeyboardSource(), settings);
        if (startTrade && await h.Trades.GetRunningAsync() is null) await h.StartTradeAsync();
        return h;
    }

    /// <summary>Creates and starts a trade (entries are discarded while none is running).</summary>
    public async Task<Trade> StartTradeAsync(string name = "Test trade", IReadOnlyDictionary<string, string?>? values = null)
    {
        var t = await Trades.CreateAsync(new TradeInput(name, values ?? new Dictionary<string, string?>()), "tester");
        return await Trades.StartAsync(t.Id, "tester");
    }

    private async Task StartAsync(Func<ISubmissionRepository, ISubmissionRepository>? wrap, SimulatedKeyboardSource source, AppSettings? settings)
    {
        Factory = new AppDbContextFactory(DatabasePath);
        await DatabaseInitializer.InitializeAsync(Factory);
        Queue = new DbWriteQueue(Factory, NullLogger<DbWriteQueue>.Instance);
        Events = new AppEvents();
        Events.Notice += n => { lock (Notices) Notices.Add(n); };
        var clock = new SystemClock();
        var s = new SettingsService(Factory, Queue, Events);
        await s.LoadAsync();
        if (settings is not null) await s.SaveAsync(settings);
        Settings = s;
        Devices = new DeviceRepository(Factory, Queue, clock);
        RealSubmissions = new SubmissionRepository(Factory, Queue, clock);
        Submissions = wrap is null ? RealSubmissions : wrap(RealSubmissions);
        Operators = new OperatorService(Factory, Queue, Events, Context, clock);
        Buffers = new InputBufferManager(Settings);
        SubmissionService = new SubmissionService(Submissions, Devices, Events, Context, clock, NullLogger<SubmissionService>.Instance);
        Source = source;
        Mapping = new DeviceMappingService(Devices, Source, Settings, Events, Context, clock, NullLogger<DeviceMappingService>.Instance);
        Pipeline = new InputPipeline(Source, Mapping, Buffers, SubmissionService, Events, NullLogger<InputPipeline>.Instance);
        Reporting = new ReportingService(Factory);
        Trades = new TradeService(Factory, Queue, Settings, clock, NullLogger<TradeService>.Instance);
        await Pipeline.StartAsync();
    }

    /// <summary>Adds a virtual numpad, an operator, and registers the numpad to that operator.</summary>
    public async Task<(SimulatedDevice Sim, Device Device, Operator Operator)> AddNumpadAsync(string logicalId, int hub, int port, string operatorName,
        string? serial = null, BindingMode? binding = BindingMode.UsbPort, string room = "Room 1")
    {
        var sim = Source.AddDevice(hub, port, serial);
        await Pipeline.DrainAsync();
        var op = await Operators.AddAsync("E-" + logicalId, operatorName, room);
        var phys = Mapping.GetPhysicalDevices().Single(p => p.Device.Primary.DeviceHandle == sim.Handle);
        var dev = await Mapping.RegisterAsync(phys.Device.PhysicalKey, new DeviceRegistrationRequest(logicalId, null, op.Id, room, $"Hub {hub}", $"Port {port}", binding));
        await Pipeline.DrainAsync();
        return (sim, dev, op);
    }

    public async Task SettleAsync()
    {
        await Pipeline.DrainAsync();
        await Queue.FlushAsync();
        await Pipeline.DrainAsync();
    }

    public ConnectionStatus StatusOf(int deviceId) => Mapping.GetRegisteredStates().Single(s => s.Device.Id == deviceId).Status;

    public async Task<IReadOnlyList<Submission>> AllSubmissionsAsync() =>
        (await RealSubmissions.QueryAsync(new SubmissionQuery { Take = 100000 })).OrderBy(s => s.Id).ToList();

    /// <summary>Simulates an application restart: stops everything and starts again on the same database file.</summary>
    public async Task<TestHarness> RestartAsync(SimulatedKeyboardSource? newSource = null)
    {
        await StopAsync();
        var h = new TestHarness(DatabasePath);
        await h.StartAsync(null, newSource ?? new SimulatedKeyboardSource(), null);
        return h;
    }

    private async Task StopAsync()
    {
        await Pipeline.DisposeAsync();
        await Queue.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { DatabasePath, DatabasePath + "-wal", DatabasePath + "-shm" })
            try { File.Delete(f); } catch { /* best effort */ }
    }
}

/// <summary>Submission repository wrapper that fails on demand (database write failure injection).</summary>
public sealed class FailingSubmissionRepository(ISubmissionRepository inner) : ISubmissionRepository
{
    public volatile bool FailWrites;
    /// <summary>When true, the write is committed but the caller still sees an exception (commit-then-crash scenario).</summary>
    public volatile bool FailAfterCommit;

    public async Task<CreateSubmissionResult> CreateAsync(NewSubmission s, CancellationToken ct = default)
    {
        if (FailWrites) throw new IOException("Simulated disk failure (database is locked / disk full)");
        var r = await inner.CreateAsync(s, ct);
        if (FailAfterCommit) throw new IOException("Simulated failure after commit");
        return r;
    }

    public Task<bool> MarkDoneAsync(long id, string user, DateTime at, CancellationToken ct = default) => inner.MarkDoneAsync(id, user, at, ct);
    public Task<IReadOnlyList<Submission>> ProcessAsync(IReadOnlyCollection<long> ids, SubmissionStatus status, string user, DateTime at, CancellationToken ct = default) =>
        inner.ProcessAsync(ids, status, user, at, ct);
    public Task<IReadOnlyList<Submission>> ProcessTradeAsync(int? tradeId, long upToSequence, SubmissionStatus status, string user, DateTime at, CancellationToken ct = default) =>
        inner.ProcessTradeAsync(tradeId, upToSequence, status, user, at, ct);
    public Task<IReadOnlyList<Submission>> QueryAsync(SubmissionQuery q, CancellationToken ct = default) => inner.QueryAsync(q, ct);
    public Task<SubmissionTotals> GetTotalsAsync(DateTime? f, DateTime? t, CancellationToken ct = default) => inner.GetTotalsAsync(f, t, ct);
    public Task<IReadOnlyList<DeviceStat>> GetDeviceStatsAsync(DateTime? f, DateTime? t, CancellationToken ct = default) => inner.GetDeviceStatsAsync(f, t, ct);
}
