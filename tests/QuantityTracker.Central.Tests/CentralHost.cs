using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Security;
using Testcontainers.PostgreSql;

namespace QuantityTracker.Central.Tests;

/// <summary>One PostgreSQL container for the whole test run; every test gets its own fresh database in it.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private int _counter;

    public Task InitializeAsync() => _container.StartAsync();
    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public async Task<string> NewDatabaseAsync()
    {
        var name = $"qtc_t{Interlocked.Increment(ref _counter)}_{Guid.NewGuid().ToString("N")[..12]}";
        await using var conn = new NpgsqlConnection(_container.GetConnectionString());
        await conn.OpenAsync();
        await using (var cmd = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", conn)) await cmd.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ConnectionString;
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}

/// <summary>The central server in memory against a fresh database, with a controllable clock.</summary>
public sealed class CentralHost : WebApplicationFactory<Program>
{
    public const string GlobalEmail = "global@qtc.test";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly string _connection;
    private readonly string _environment;
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero));

    private CentralHost(string connection, string environment)
    {
        _connection = connection;
        _environment = environment;
    }

    public static async Task<CentralHost> StartAsync(PostgresFixture pg, string environment = "Testing")
    {
        var host = new CentralHost(await pg.NewDatabaseAsync(), environment);
        _ = host.Server; // builds the app: migrates and creates the first global admin
        return host;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(_environment);
        builder.UseSetting("ConnectionStrings:Central", _connection);
        builder.UseSetting("Database:MigrateOnStartup", "true");
        builder.UseSetting("Bootstrap:GlobalAdminEmail", GlobalEmail);
        builder.ConfigureServices(s => s.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock)));
    }

    public HttpClient As(string email)
    {
        var c = CreateClient();
        c.DefaultRequestHeaders.Add(DevHeaderAuthenticationHandler.Header, email);
        c.DefaultRequestHeaders.Add(Actor.PcHeader, "TEST-PC");
        return c;
    }

    public HttpClient Global() => As(GlobalEmail);

    public async Task<T> WithDbAsync<T>(Func<CentralDbContext, Task<T>> work)
    {
        using var scope = Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<CentralDbContext>());
    }

    public async Task WithScopeAsync(Func<IServiceProvider, Task> work)
    {
        using var scope = Services.CreateScope();
        await work(scope.ServiceProvider);
    }
}

public static class HttpExtensions
{
    public static async Task<T> ReadAsync<T>(this HttpResponseMessage r)
    {
        if (!r.IsSuccessStatusCode)
            throw new InvalidOperationException($"{(int)r.StatusCode} {r.RequestMessage?.Method} {r.RequestMessage?.RequestUri}: {await r.Content.ReadAsStringAsync()}");
        return (await r.Content.ReadFromJsonAsync<T>(CentralHost.Json))!;
    }

    public static async Task<T> PostAsync<T>(this HttpClient c, string url, object body) =>
        await (await c.PostAsJsonAsync(url, body, CentralHost.Json)).ReadAsync<T>();

    public static async Task<T> PutAsync<T>(this HttpClient c, string url, object body) =>
        await (await c.PutAsJsonAsync(url, body, CentralHost.Json)).ReadAsync<T>();

    public static async Task<T> GetAsync<T>(this HttpClient c, string url) => await (await c.GetAsync(url)).ReadAsync<T>();

    public static Task<HttpResponseMessage> PostRawAsync(this HttpClient c, string url, object body) => c.PostAsJsonAsync(url, body, CentralHost.Json);
    public static Task<HttpResponseMessage> PutRawAsync(this HttpClient c, string url, object body) => c.PutAsJsonAsync(url, body, CentralHost.Json);
}
