using Microsoft.Extensions.Logging;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.StationSync;

namespace QuantityTracker.Infrastructure.Central;

/// <summary>
/// Runs the outbox sync while this PC is registered as a station, and registers or forgets the PC (WP06, US03, US08).
/// The app keeps recording whatever happens here: sync only ever reads the outbox and marks entries as sent.
/// </summary>
public sealed class CentralSyncService(
    StationConfigStore config, IOutboxStore outbox, AppEvents events, IClock clock, ILoggerFactory loggers) : IAsyncDisposable
{
    private readonly ILogger _logger = loggers.CreateLogger<CentralSyncService>();
    private readonly object _gate = new();
    private SyncEngine? _engine;
    private CancellationTokenSource? _stop;
    private Task? _run;
    private bool _skewAlerted;

    /// <summary>Lets tests route the station's connection to an in-memory server.</summary>
    internal Func<Uri, string, IStationTransport> TransportFactory { get; set; } = (server, key) => new SignalRStationTransport(server, key);
    internal HttpClient Http { get; set; } = new() { Timeout = TimeSpan.FromSeconds(30) };

    public StationConfig? Registration => config.Current;
    public SyncStatus Status { get; private set; } = SyncStatus.Starting;
    public event Action<SyncStatus>? StatusChanged;

    public void Start()
    {
        lock (_gate)
        {
            if (_run is not null || config.Current is not { } reg) return;
            var server = new Uri(reg.ServerUrl);
            var key = config.Key;
            var engine = new SyncEngine(outbox, () => TransportFactory(server, key), TimeProvider.System, null, loggers.CreateLogger<SyncEngine>());
            engine.StatusChanged += OnStatus;
            engine.EntryRejected += ack => events.PublishNotice(NoticeSeverity.Error,
                $"The central server refused an entry and will not count it: {ack.Reason}");
            events.SubmissionCreated += OnSubmissionCreated;
            _engine = engine;
            _stop = new CancellationTokenSource();
            _run = Task.Run(() => engine.RunAsync(_stop.Token));
            _logger.LogInformation("Station sync started: station {Id}, room {Room}, server {Server}", reg.StationId, reg.RoomName, reg.ServerUrl);
        }
    }

    public async Task StopAsync()
    {
        Task? run;
        SyncEngine? engine;
        lock (_gate)
        {
            run = _run;
            engine = _engine;
            _stop?.Cancel();
            events.SubmissionCreated -= OnSubmissionCreated;
            _run = null;
            _engine = null;
        }
        if (run is not null) await run;
        if (engine is not null) await engine.DisposeAsync();
        _stop?.Dispose();
        _stop = null;
        OnStatus(SyncStatus.Starting);
    }

    /// <summary>The server address, checked: https, or plain http only for a server on this PC. Returns it trimmed.</summary>
    public static string CheckServerUrl(string? serverUrl)
    {
        if (!Uri.TryCreate((serverUrl ?? "").Trim(), UriKind.Absolute, out var server) || server.Scheme is not ("https" or "http"))
            throw new DomainValidationException("Enter the server address, for example https://qtc.newjaisa.com.");
        if (server.Scheme == "http" && !server.IsLoopback)
            throw new DomainValidationException("Use an https:// address. Plain http is allowed only for a server on this PC.");
        return server.ToString();
    }

    /// <summary>Uses a one-time code from an admin to register this PC to its room, then starts syncing.</summary>
    public async Task<StationConfig> RegisterAsync(string serverUrl, string code, string pcName, CancellationToken ct = default)
    {
        var server = new Uri(CheckServerUrl(serverUrl));
        if (string.IsNullOrWhiteSpace(code)) throw new DomainValidationException("Enter the registration code from your admin.");

        var response = await StationRegistrar.RegisterAsync(Http, server, code.Trim(), pcName.Trim(), ct);
        await StopAsync();
        config.Save(server.GetLeftPart(UriPartial.Authority), response.StationId, response.RoomId, response.RoomName, response.Key, clock.UtcNow);
        _logger.LogInformation("Registered as station {Id} in room {Room}", response.StationId, response.RoomName);
        Start();
        return config.Current!;
    }

    /// <summary>Forgets the registration on this PC. Ask an admin to revoke the PC on the server as well.</summary>
    public async Task ForgetAsync()
    {
        await StopAsync();
        config.Clear();
        _logger.LogWarning("Station registration removed from this PC");
    }

    private void OnSubmissionCreated(Submission s)
    {
        if (s.CentralState == CentralSyncState.Waiting) _engine?.Nudge();
    }

    private void OnStatus(SyncStatus status)
    {
        Status = status;
        if (status.ClockAlert && !_skewAlerted)
        {
            _skewAlerted = true;
            events.PublishNotice(NoticeSeverity.Warning,
                $"This PC's clock is {Math.Abs(status.ClockSkewMs!.Value) / 1000:N1} s off the server's. Ask IT to fix Windows time sync.");
        }
        try { StatusChanged?.Invoke(status); }
        catch (Exception e) { _logger.LogWarning(e, "Sync status subscriber failed"); }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        Http.Dispose();
    }
}
