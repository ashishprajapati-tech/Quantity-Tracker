using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.Infrastructure.Services;
using QuantityTracker.Server.Security;
using QuantityTracker.Server.Services;

namespace QuantityTracker.Server.Hosting;

/// <summary>
/// Exclusive lock on &lt;DataDir&gt;\server.lock for the life of the process: a second server instance on the same data
/// folder refuses to start, so there is only ever one coordinator handing out FCFS numbers for a database.
/// (The sequence is additionally allocated inside SQLite's write lock, so even a misconfigured second writer could not
/// assign a duplicate number — it would only serialize behind the first.)
/// </summary>
public sealed class SingleInstanceLock : IDisposable
{
    private FileStream? _stream;

    public void Acquire(string dataDir)
    {
        var path = Path.Combine(dataDir, "server.lock");
        try
        {
            _stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            var pid = System.Text.Encoding.ASCII.GetBytes(Environment.ProcessId.ToString());
            _stream.Write(pid);
            _stream.Flush();
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException($"Another Quantity Tracker server is already running on the data folder '{dataDir}'. Only one server may own a database.", ex);
        }
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }
}

public sealed class ServerInitializer(
    AppPaths paths,
    AppDbContextFactory factory,
    ISettingsService settings,
    NetworkSettingsService network,
    AdminAuthService admins,
    SimulationSeeder seeder,
    SingleInstanceLock instanceLock,
    IOptions<ServerOptions> options,
    ILogger<ServerInitializer> logger)
{
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        instanceLock.Acquire(paths.DataDir);
        logger.LogInformation("Database: {Path}", paths.DatabasePath);

        // Staged restore (deploy/server/Restore-ServerDatabase.ps1 drops the backup next to the database as *.pending-restore).
        // The FCFS high-water mark of the database being replaced is carried over, so a sequence number that was already
        // handed out after the backup was taken is never issued a second time.
        long previousHighWater = 0;
        if (File.Exists(paths.PendingRestorePath))
        {
            previousHighWater = ReadHighWater(paths.DatabasePath);
            var kept = BackupService.ApplyPendingRestore(paths);
            logger.LogWarning("Database restored from a backup; the previous database was kept as {Kept}", kept);
        }

        await DatabaseInitializer.InitializeAsync(factory, ct);
        if (previousHighWater > 0)
        {
            await using var db = factory.CreateDbContext();
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE SequenceCounters SET LastValue = MAX(LastValue, {0}) WHERE Name = {1}", [previousHighWater, SequenceCounter.Submissions], ct);
            logger.LogWarning("FCFS sequence continues after {HighWater} (high-water mark before the restore)", previousHighWater);
        }
        await settings.LoadAsync(ct);
        await network.LoadAsync(ct);
        if (options.Value.Simulation) await seeder.SeedIfEmptyAsync(ct);
        if (await admins.CountAsync(ct) == 0)
            logger.LogWarning("No administrator account exists. Create one with:  QuantityTracker.Server.exe create-admin <username>");
    }

    /// <summary>Highest FCFS number ever issued by a database file (counter row or live rows), 0 if none/unreadable.</summary>
    internal static long ReadHighWater(string databasePath)
    {
        if (!File.Exists(databasePath)) return 0;
        try
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT MAX(COALESCE((SELECT LastValue FROM SequenceCounters WHERE Name = 'Submissions'), 0), COALESCE((SELECT MAX(FcfsSequence) FROM Submissions), 0))";
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
        }
        catch (SqliteException)
        {
            return 0; // pre-network schema or damaged file: nothing to carry over
        }
    }
}

/// <summary>Simulation mode only: demo rooms, 50 operators with predictable PINs, and a demo administrator.</summary>
public sealed class SimulationSeeder(
    IDbContextFactory<AppDbContext> factory,
    DbWriteQueue writer,
    SecretHasher hasher,
    AdminAuthService admins,
    AppPaths paths,
    IClock clock,
    ILogger<SimulationSeeder> logger)
{
    public const string AdminUser = "admin";
    public const string AdminPassword = "simulation-admin";
    public const int Operators = 50;

    /// <summary>Simulation PIN for an operator number: "9" + the number padded to 5 digits (op 7 → 900007).</summary>
    public static string PinFor(int n) => "9" + n.ToString("00000");
    public static string NumberFor(int n) => n.ToString("000");

    public async Task SeedIfEmptyAsync(CancellationToken ct)
    {
        await using (var db = await factory.CreateDbContextAsync(ct))
            if (await db.Rooms.AnyAsync(ct)) return;

        var now = clock.UtcNow;
        var hashes = Enumerable.Range(1, Operators).Select(n => hasher.Hash(PinFor(n))).ToList();
        await writer.EnqueueAsync(async (db, c) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(c);
            var rooms = new[] { ("R1", "Room 1 – Assembly"), ("R2", "Room 2 – Packing"), ("R3", "Room 3 – Inspection") }
                .Select(r => new Room { Code = r.Item1, Name = r.Item2, IsActive = true, CreatedAtUtc = now, UpdatedAtUtc = now }).ToList();
            db.Rooms.AddRange(rooms);
            await db.SaveChangesAsync(c);
            for (var n = 1; n <= Operators; n++)
            {
                var room = rooms[(n - 1) % rooms.Count];
                var op = new Operator { EmployeeCode = NumberFor(n), Name = $"Sim Operator {n:00}", Location = room.Name, RoomId = room.Id, IsActive = true, CreatedAt = now, UpdatedAt = now };
                db.Operators.Add(op);
                await db.SaveChangesAsync(c);
                db.OperatorCredentials.Add(new OperatorCredential { OperatorId = op.Id, PinHash = hashes[n - 1], IssuedAtUtc = now, IssuedBy = "simulation", Version = 1 });
            }
            await db.SaveChangesAsync(c);
            await tx.CommitAsync(c);
        }, ct);
        await admins.CreateAsync(AdminUser, "Simulation admin", AdminRoles.Administrator, AdminPassword, "simulation", ct);

        var file = Path.Combine(paths.Root, "SIMULATION-CREDENTIALS.txt");
        await File.WriteAllTextAsync(file,
            "SIMULATION MODE ONLY - separate database, demo data.\r\n" +
            $"Admin console: /admin   user '{AdminUser}'   password '{AdminPassword}'\r\n" +
            "Rooms: R1, R2, R3 (operator n is in room R((n-1) mod 3 + 1))\r\n" +
            "Operators: 001 ... 050   PIN = '9' + 5-digit number (001 -> 900001)\r\n", ct);
        logger.LogWarning("Simulation data seeded: 3 rooms, {Count} operators, admin '{Admin}'. See {File}", Operators, AdminUser, file);
    }
}

/// <summary>Ends stale (no heartbeat) and out-of-lifetime sessions periodically, so their operators can log in elsewhere.</summary>
public sealed class SessionSweeper(OperatorSessionService sessions, IOptions<ServerOptions> options, ILogger<SessionSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, options.Value.SessionSweepSeconds)));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try { await sessions.SweepAsync(stoppingToken); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { logger.LogError(ex, "Session sweep failed"); }
        }
    }
}

/// <summary>Consistent online backups (SQLite backup API through the writer) on a schedule, keeping the newest N.</summary>
public sealed class ScheduledBackupService(BackupService backup, AppPaths paths, IOptions<ServerOptions> options, ILogger<ScheduledBackupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        if (o.BackupIntervalHours <= 0) return;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(o.BackupIntervalHours));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                var dir = string.IsNullOrWhiteSpace(o.BackupDirectory) ? paths.BackupDir : o.BackupDirectory;
                var file = await backup.BackupAsync(dir, stoppingToken);
                logger.LogInformation("Scheduled backup written: {File}", file);
                var prefix = Path.GetFileNameWithoutExtension(paths.DatabasePath) + "_";
                foreach (var old in new DirectoryInfo(dir).GetFiles(prefix + "*.db").OrderByDescending(f => f.CreationTimeUtc).Skip(Math.Max(1, o.BackupRetentionCount)))
                {
                    old.Delete();
                    logger.LogInformation("Old backup removed: {File}", old.Name);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { logger.LogError(ex, "Scheduled backup FAILED"); }
        }
    }
}

/// <summary>Maps domain/validation errors to JSON; never leaks stack traces.</summary>
public static class ErrorHandling
{
    public static void UseApiErrors(this WebApplication app)
    {
        app.UseExceptionHandler(builder => builder.Run(async ctx =>
        {
            var ex = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
            var (status, error) = ex switch
            {
                DomainValidationException d => (400, new ApiError(ErrorCodes.ValidationFailed, d.Message)),
                BadHttpRequestException b => (b.StatusCode, new ApiError(ErrorCodes.ValidationFailed, "Invalid request.")),
                SqliteException { SqliteErrorCode: 5 or 6 } => (503, new ApiError(ErrorCodes.ServerBusy, "The database is busy. Try again.", true)),
                _ => (500, new ApiError("server_error", "Unexpected server error. It has been logged.")),
            };
            if (status >= 500) ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Errors").LogError(ex, "Unhandled error on {Path}", ctx.Request.Path);
            ctx.Response.StatusCode = status;
            ctx.Response.Headers.CacheControl = "no-store";
            await ctx.Response.WriteAsJsonAsync(error);
        }));
    }
}

/// <summary>Maintenance commands: create-admin, reset-admin-password.</summary>
public static class AdminCommandLine
{
    public static bool IsCommand(string[] args) => args.Length > 0 && args[0] is "create-admin" or "reset-admin-password";

    public static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        var factory = services.GetRequiredService<AppDbContextFactory>();
        await DatabaseInitializer.InitializeAsync(factory);
        var auth = services.GetRequiredService<AdminAuthService>();
        await services.GetRequiredService<NetworkSettingsService>().LoadAsync();
        if (args.Length < 2)
        {
            Console.Error.WriteLine($"Usage: QuantityTracker.Server {args[0]} <username> [--password-stdin] [--role Administrator|Supervisor]");
            return 2;
        }
        var user = args[1];
        var password = args.Contains("--password-stdin") ? Console.In.ReadLine() ?? "" : ReadPasswordTwice();
        try
        {
            if (args[0] == "create-admin")
            {
                var roleIdx = Array.IndexOf(args, "--role");
                var role = roleIdx > 0 && roleIdx + 1 < args.Length ? args[roleIdx + 1] : AdminRoles.Administrator;
                await auth.CreateAsync(user, user, role, password, "console:" + Environment.UserName);
                Console.WriteLine($"Administrator '{user}' ({role}) created.");
            }
            else
            {
                await using var db = factory.CreateDbContext();
                var u = await db.AdminUsers.AsNoTracking().FirstOrDefaultAsync(x => x.UserName == user);
                if (u is null)
                {
                    Console.Error.WriteLine($"No administrator '{user}'.");
                    return 1;
                }
                await auth.UpdateAsync(u.Id, null, null, password, true, "console:" + Environment.UserName);
                Console.WriteLine($"Password for '{user}' reset; the account is enabled and unlocked.");
            }
            await services.GetRequiredService<DbWriteQueue>().FlushAsync();
            return 0;
        }
        catch (DomainValidationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static string ReadPasswordTwice()
    {
        var a = ReadHidden("Password: ");
        var b = ReadHidden("Repeat password: ");
        if (a != b) throw new DomainValidationException("The passwords do not match.");
        return a;
    }

    private static string ReadHidden(string prompt)
    {
        Console.Write(prompt);
        var sb = new System.Text.StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; }
            else if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
        }
        Console.WriteLine();
        return sb.ToString();
    }
}
