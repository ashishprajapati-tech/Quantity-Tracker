using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using QuantityTracker.Contracts;

namespace QuantityTracker.StationSync;

/// <summary>The station's link to the central server. Behind an interface so the sync loop is tested with a link that drops.</summary>
public interface IStationTransport : IAsyncDisposable
{
    bool IsConnected { get; }
    /// <summary>Raised when the connection is lost (the sync loop then reconnects).</summary>
    event Action? Disconnected;
    Task ConnectAsync(CancellationToken ct);
    Task<StationWelcome> HelloAsync(StationHello hello, CancellationToken ct);
    Task<IReadOnlyList<EntryAck>> SendAsync(IReadOnlyList<EntryInput> entries, CancellationToken ct);
    Task ReportPendingAsync(int pending, CancellationToken ct);
}

/// <summary>SignalR (WebSocket) link signed with the station key. Reconnecting is left to <see cref="SyncEngine"/>.</summary>
public sealed class SignalRStationTransport : IStationTransport
{
    private readonly HubConnection _connection;

    /// <param name="configure">Lets tests route the connection to an in-memory server.</param>
    public SignalRStationTransport(Uri server, string stationKey, Action<HttpConnectionOptions>? configure = null)
    {
        _connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server, LiveHubNames.Path), o =>
            {
                o.Headers["Authorization"] = "Station " + stationKey;
                configure?.Invoke(o);
            })
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .Build();
        _connection.Closed += _ =>
        {
            Disconnected?.Invoke();
            return Task.CompletedTask;
        };
    }

    public bool IsConnected => _connection.State == HubConnectionState.Connected;
    public event Action? Disconnected;

    public async Task ConnectAsync(CancellationToken ct)
    {
        if (_connection.State == HubConnectionState.Disconnected) await _connection.StartAsync(ct);
    }

    public Task<StationWelcome> HelloAsync(StationHello hello, CancellationToken ct) =>
        _connection.InvokeAsync<StationWelcome>(LiveHubNames.Hello, hello, ct);

    public async Task<IReadOnlyList<EntryAck>> SendAsync(IReadOnlyList<EntryInput> entries, CancellationToken ct) =>
        await _connection.InvokeAsync<List<EntryAck>>(LiveHubNames.SendEntries, entries, ct);

    public Task ReportPendingAsync(int pending, CancellationToken ct) => _connection.InvokeAsync(LiveHubNames.ReportPending, pending, ct);

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}

/// <summary>Turns a one-time code into this PC's station key (US03).</summary>
public static class StationRegistrar
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static async Task<RegisterStationResponse> RegisterAsync(HttpClient http, Uri server, string code, string pcName, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync(new Uri(server, "/station/register"), new RegisterStationRequest(code, pcName), Json, ct);
        if (!response.IsSuccessStatusCode)
        {
            var detail = await ReadProblemAsync(response, ct);
            throw new StationRegistrationException(detail ?? $"The server answered {(int)response.StatusCode} {response.ReasonPhrase}.");
        }
        return (await response.Content.ReadFromJsonAsync<RegisterStationResponse>(Json, ct))!;
    }

    private static async Task<string?> ReadProblemAsync(HttpResponseMessage r, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("detail", out var d) ? d.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public sealed class StationRegistrationException(string message) : Exception(message);
