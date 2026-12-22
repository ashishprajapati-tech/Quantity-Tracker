using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using QuantityTracker.Central.Domain;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Central.Data;

public class CentralDbContext(DbContextOptions<CentralDbContext> options) : DbContext(options)
{
    public DbSet<Region> Regions => Set<Region>();
    public DbSet<Room> Rooms => Set<Room>();
    public DbSet<TradeGroup> TradeGroups => Set<TradeGroup>();
    public DbSet<TradeGroupRoom> TradeGroupRooms => Set<TradeGroupRoom>();
    public DbSet<PendingRoomMove> PendingRoomMoves => Set<PendingRoomMove>();
    public DbSet<Station> Stations => Set<Station>();
    public DbSet<RegistrationCode> RegistrationCodes => Set<RegistrationCode>();
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<AuditLog> AuditLog => Set<AuditLog>();
    public DbSet<CentralTrade> Trades => Set<CentralTrade>();
    public DbSet<Entry> Entries => Set<Entry>();
    public DbSet<ImportedEntry> ImportedEntries => Set<ImportedEntry>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Region>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(80);
            e.Property(x => x.Country).HasMaxLength(60);
            e.Property(x => x.TimeZoneId).HasMaxLength(60);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.HasIndex(x => x.Name).IsUnique();
        });

        b.Entity<Room>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(80);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.HasOne(x => x.Region).WithMany().HasForeignKey(x => x.RegionId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.RegionId, x.Name }).IsUnique();
        });

        b.Entity<TradeGroup>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(80);
            e.Property(x => x.Scope).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.HomeTimeZoneId).HasMaxLength(60);
            e.HasIndex(x => x.Name).IsUnique();
            e.HasOne<Region>().WithMany().HasForeignKey(x => x.RegionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<TradeGroupRoom>(e =>
        {
            e.HasOne<TradeGroup>().WithMany().HasForeignKey(x => x.TradeGroupId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Restrict);
            // A room is in exactly one group at a time (AC11).
            e.HasIndex(x => x.RoomId).IsUnique().HasFilter("\"ToUtc\" IS NULL").HasDatabaseName("UX_TradeGroupRooms_OneCurrent");
            e.HasIndex(x => new { x.TradeGroupId, x.ToUtc });
        });

        b.Entity<PendingRoomMove>(e =>
        {
            e.HasKey(x => x.RoomId);
            e.Property(x => x.RequestedBy).HasMaxLength(254);
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<TradeGroup>().WithMany().HasForeignKey(x => x.TargetTradeGroupId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Station>(e =>
        {
            e.Property(x => x.PcName).HasMaxLength(80);
            e.Property(x => x.KeyHash).HasMaxLength(64);
            e.Property(x => x.RegisteredBy).HasMaxLength(254);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.KeyHash).IsUnique();
        });

        b.Entity<RegistrationCode>(e =>
        {
            e.Property(x => x.CodeHash).HasMaxLength(64);
            e.Property(x => x.CreatedBy).HasMaxLength(254);
            e.HasIndex(x => x.CodeHash).IsUnique();
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Station>().WithMany().HasForeignKey(x => x.StationId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<AppUser>(e =>
        {
            e.ToTable("Users");
            e.Property(x => x.Email).HasMaxLength(254);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Role).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.HasIndex(x => x.Email).IsUnique();
            e.HasOne<Region>().WithMany().HasForeignKey(x => x.RegionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<AuditLog>(e =>
        {
            e.ToTable("AuditLog");
            e.Property(x => x.Actor).HasMaxLength(254);
            e.Property(x => x.Action).HasMaxLength(60);
            e.Property(x => x.Target).HasMaxLength(200);
            e.Property(x => x.Pc).HasMaxLength(80);
            e.HasIndex(x => x.AtUtc);
            e.HasIndex(x => new { x.RegionId, x.AtUtc });
        });

        b.Entity<CentralTrade>(e =>
        {
            e.ToTable("Trades");
            e.Property(x => x.Name).HasMaxLength(TradeNames.MaxNameLength);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.NamingKey).HasMaxLength(32);
            e.Property(x => x.SubmittedBy).HasMaxLength(254);
            e.Property(x => x.OverrideReason).HasMaxLength(500);
            e.HasOne<TradeGroup>().WithMany().HasForeignKey(x => x.TradeGroupId).OnDelete(DeleteBehavior.Restrict);
            // Each trade group has exactly one open trade (AC12).
            e.HasIndex(x => x.TradeGroupId).IsUnique().HasFilter("\"Status\" = 'Open'").HasDatabaseName("UX_Trades_OneOpenPerGroup");
            e.HasIndex(x => new { x.TradeGroupId, x.OpenedAtUtc });
        });

        b.Entity<Entry>(e =>
        {
            e.Property(x => x.NumpadId).HasMaxLength(40);
            e.Property(x => x.OperatorName).HasMaxLength(100);
            e.HasIndex(x => x.EntryId).IsUnique();
            e.HasIndex(x => new { x.TradeGroupId, x.Sequence }).IsUnique();
            e.HasIndex(x => new { x.TradeId, x.Sequence });
            e.HasOne<TradeGroup>().WithMany().HasForeignKey(x => x.TradeGroupId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.RoomId, x.ArrivedAtUtc });
            e.HasOne<CentralTrade>().WithMany().HasForeignKey(x => x.TradeId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Station>().WithMany().HasForeignKey(x => x.StationId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ImportedEntry>(e =>
        {
            e.Property(x => x.PcName).HasMaxLength(100);
            e.Property(x => x.TradeName).HasMaxLength(TradeNames.MaxNameLength);
            e.Property(x => x.NumpadId).HasMaxLength(40);
            e.Property(x => x.OperatorName).HasMaxLength(100);
            e.Property(x => x.Status).HasMaxLength(16);
            e.HasIndex(x => x.SubmissionGuid).IsUnique();
            e.HasIndex(x => new { x.RoomId, x.TypedAtUtc });
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Station>().WithMany().HasForeignKey(x => x.StationId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

/// <summary>Used by dotnet ef only. Real connection strings come from configuration.</summary>
public sealed class CentralDbContextFactory : IDesignTimeDbContextFactory<CentralDbContext>
{
    public CentralDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<CentralDbContext>()
            .UseNpgsql("Host=localhost;Port=55432;Database=qtc_design;Username=qtc;Password=design-time-only")
            .Options);
}
