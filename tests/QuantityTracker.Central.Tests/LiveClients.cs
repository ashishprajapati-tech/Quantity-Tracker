using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using QuantityTracker.Central.Security;
using QuantityTracker.Central.Services;
using QuantityTracker.Contracts;

namespace QuantityTracker.Central.Tests;

/// <summary>A registered station PC in a test: its key, an HTTP client signed with it, and a way to open the live hub.</summary>
public sealed record TestStation(int Id, string Key, int RoomId, HttpClient Http);

/// <summary>A hub connection that records every event it receives, to await them in order.</summary>
public sealed class LiveProbe : IAsyncDisposable
{
    public HubConnection Connection { get; }
    public Channel<LiveEntry> Entries { get; } = Channel.CreateUnbounded<LiveEntry>();
    public Channel<RoomStatus> Rooms { get; } = Channel.CreateUnbounded<RoomStatus>();
    public TaskCompletionSource<Exception?> Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LiveProbe(HubConnection connection)
    {
        Connection = connection;
        connection.On<List<LiveEntry>>(LiveHubNames.EntryEvent, list => { foreach (var e in list) Entries.Writer.TryWrite(e); });
        connection.On<RoomStatus>(LiveHubNames.RoomStatusEvent, s => Rooms.Writer.TryWrite(s));
        connection.Closed += e => { Closed.TrySetResult(e); return Task.CompletedTask; };
    }

    public async Task<LiveEntry> NextEntryAsync() => await Entries.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    public async Task<List<LiveEntry>> NextEntriesAsync(int count)
    {
        var list = new List<LiveEntry>();
        while (list.Count < count) list.Add(await NextEntryAsync());
        return list;
    }

    /// <summary>Waits for the room status matching <paramref name="match"/>, skipping earlier ones.</summary>
    public async Task<RoomStatus> RoomStatusAsync(Func<RoomStatus, bool> match)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var s = await Rooms.Reader.ReadAsync(cts.Token);
            if (match(s)) return s;
        }
    }

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}

public static class LiveClients
{
    public static async Task<LiveProbe> HubAsync(this CentralHost host, IDictionary<string, string> headers)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(host.Server.BaseAddress, LiveHubNames.Path.TrimStart('/')), o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (context, ct) =>
                {
                    var ws = host.Server.CreateWebSocketClient();
                    ws.ConfigureRequest = r => { foreach (var (k, v) in headers) r.Headers[k] = v; };
                    return await ws.ConnectAsync(context.Uri, ct);
                };
            })
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .Build();
        var probe = new LiveProbe(connection);
        await connection.StartAsync();
        return probe;
    }

    public static Task<LiveProbe> AdminHubAsync(this CentralHost host, string email) =>
        host.HubAsync(new Dictionary<string, string> { [DevHeaderAuthenticationHandler.Header] = email });

    public static Task<LiveProbe> StationHubAsync(this CentralHost host, TestStation s) =>
        host.HubAsync(new Dictionary<string, string> { ["Authorization"] = StationAuthenticationHandler.Prefix + s.Key });

    /// <summary>Issues a code as <paramref name="admin"/> and registers a PC with it.</summary>
    public static async Task<TestStation> RegisterStationAsync(this CentralHost host, HttpClient admin, int roomId, string pc = "PC-1")
    {
        var code = await admin.PostAsync<RegistrationCodeView>($"/api/rooms/{roomId}/registration-codes", new { });
        var reg = await host.CreateClient().PostAsync<RegisterStationResponse>("/station/register", new RegisterStationRequest(code.Code, pc));
        return new TestStation(reg.StationId, reg.Key, reg.RoomId, host.StationClient(reg.Key));
    }

    public static HttpClient StationClient(this CentralHost host, string key)
    {
        var c = host.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Station", key);
        return c;
    }

    public static EntryInput Entry(int quantity, string numpad = "NP-1", string op = "Asha", DateTime? typed = null) =>
        new(Guid.NewGuid(), numpad, op, quantity, typed ?? DateTime.UtcNow);

    public static Task<List<EntryAck>> SendAsync(this TestStation s, params EntryInput[] entries) =>
        s.Http.PostAsync<List<EntryAck>>("/station/entries", entries);
}
