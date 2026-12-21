using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using QuantityTracker.Contracts;

namespace QuantityTracker.Server.Services;

/// <summary>Admin dashboards subscribe to this hub (cookie-authenticated, administrators only). Server → client only.</summary>
[Microsoft.AspNetCore.Authorization.Authorize(AuthenticationSchemes = Security.AuthSchemes.Admin)]
public sealed class QueueHub : Hub
{
    public const string AdminsGroup = "admins";

    public override async Task OnConnectedAsync()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, AdminsGroup);
        await base.OnConnectedAsync();
    }
}

/// <summary>
/// Real-time fan-out AFTER commit. Notifications go through an ordered channel to a single sender, so the commit path is
/// never blocked by a slow or broken dashboard connection, and events leave the server in commit (sequence) order.
/// A notification failure is logged and otherwise ignored: the data is already safe in the database, and dashboards
/// reconcile by sequence number on reconnect or when they see a gap.
/// </summary>
public sealed class QueueBroadcaster : BackgroundService
{
    private readonly Channel<(string Method, object Payload)> _channel = Channel.CreateUnbounded<(string, object)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly IHubContext<QueueHub> _hub;
    private readonly ILogger<QueueBroadcaster> _logger;

    public QueueBroadcaster(IHubContext<QueueHub> hub, ILogger<QueueBroadcaster> logger)
    {
        _hub = hub;
        _logger = logger;
    }

    /// <summary>Test hook: observe every event in the order it is sent.</summary>
    public event Action<string, object>? Sent;

    public void Committed(QueueItemDto item) => _channel.Writer.TryWrite((HubEvents.SubmissionCommitted, item));
    public void Processed(SubmissionsProcessedDto batch) => _channel.Writer.TryWrite((HubEvents.SubmissionsProcessed, batch));
    public void Trade(TradeDto trade) => _channel.Writer.TryWrite((HubEvents.TradeChanged, trade));
    public void Presence(PresenceChangedDto item) => _channel.Writer.TryWrite((HubEvents.PresenceChanged, item));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var (method, payload) in _channel.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await _hub.Clients.Group(QueueHub.AdminsGroup).SendAsync(method, payload, stoppingToken);
                    Sent?.Invoke(method, payload);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Real-time notification {Method} failed; dashboards will reconcile from the database", method);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }
}
