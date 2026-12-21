using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Infrastructure.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Operator> Operators => Set<Operator>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<Submission> Submissions => Set<Submission>();
    public DbSet<DeviceEvent> DeviceEvents => Set<DeviceEvent>();
    public DbSet<AppSetting> ApplicationSettings => Set<AppSetting>();
    public DbSet<DeviceAssignment> DeviceAssignments => Set<DeviceAssignment>();
    public DbSet<AuditEntry> AuditLog => Set<AuditEntry>();

    // Network (multi-operator web) model
    public DbSet<Room> Rooms => Set<Room>();
    public DbSet<OperatorCredential> OperatorCredentials => Set<OperatorCredential>();
    public DbSet<OperatorSession> OperatorSessions => Set<OperatorSession>();
    public DbSet<AdminUser> AdminUsers => Set<AdminUser>();
    public DbSet<AdminSession> AdminSessions => Set<AdminSession>();
    public DbSet<LoginAttempt> LoginAttempts => Set<LoginAttempt>();
    public DbSet<SubmissionAuditEvent> SubmissionAuditEvents => Set<SubmissionAuditEvent>();
    public DbSet<SequenceCounter> SequenceCounters => Set<SequenceCounter>();
    public DbSet<Trade> Trades => Set<Trade>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Operator>(e =>
        {
            e.ToTable("Operators");
            e.Property(x => x.EmployeeCode).HasMaxLength(50).IsRequired();
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Location).HasMaxLength(100);
            e.HasIndex(x => x.EmployeeCode).IsUnique();
            e.HasIndex(x => x.RoomId);
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Device>(e =>
        {
            e.ToTable("Devices");
            e.Ignore(x => x.HubPortLabel);
            e.Property(x => x.LogicalDeviceId).HasMaxLength(50).IsRequired();
            e.Property(x => x.FriendlyName).HasMaxLength(200);
            e.Property(x => x.RawInputDeviceName).HasMaxLength(500);
            e.Property(x => x.PnpInstanceId).HasMaxLength(400);
            e.Property(x => x.UsbDeviceInstanceId).HasMaxLength(400);
            e.Property(x => x.HardwareId).HasMaxLength(400);
            e.Property(x => x.VendorId).HasMaxLength(8);
            e.Property(x => x.ProductId).HasMaxLength(8);
            e.Property(x => x.SerialNumber).HasMaxLength(200);
            e.Property(x => x.UsbLocationPath).HasMaxLength(400);
            e.Property(x => x.UsbLocationInfo).HasMaxLength(200);
            e.Property(x => x.ContainerId).HasMaxLength(64);
            e.Property(x => x.HubLabel).HasMaxLength(50);
            e.Property(x => x.PortLabel).HasMaxLength(50);
            e.Property(x => x.Location).HasMaxLength(100);
            e.Property(x => x.BindingMode).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.ConnectionStatus).HasConversion<string>().HasMaxLength(20);
            e.HasOne(x => x.AssignedOperator).WithMany().HasForeignKey(x => x.AssignedOperatorId).OnDelete(DeleteBehavior.Restrict);

            // Integrity guards (active registrations only; retired rows keep history).
            e.HasIndex(x => x.LogicalDeviceId).IsUnique().HasFilter("\"IsRetired\" = 0");
            e.HasIndex(x => x.UsbLocationPath).IsUnique().HasFilter("\"UsbLocationPath\" IS NOT NULL AND \"IsRetired\" = 0");
            e.HasIndex(x => x.AssignedOperatorId).IsUnique().HasFilter("\"AssignedOperatorId\" IS NOT NULL AND \"IsRetired\" = 0");
        });

        b.Entity<Submission>(e =>
        {
            e.ToTable("Submissions");
            e.Property(x => x.OperatorNameSnapshot).HasMaxLength(100).IsRequired();
            e.Property(x => x.OperatorCodeSnapshot).HasMaxLength(50);
            e.Property(x => x.LogicalDeviceIdSnapshot).HasMaxLength(50).IsRequired();
            e.Property(x => x.LocationSnapshot).HasMaxLength(100);
            e.Property(x => x.HubPortSnapshot).HasMaxLength(110);
            e.Property(x => x.UsbLocationSnapshot).HasMaxLength(400);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.ProcessedBy).HasMaxLength(100);
            e.Property(x => x.Source).HasMaxLength(20);
            e.Property(x => x.SourceType).HasConversion<string>().HasMaxLength(20);
            // The request identity (idempotency key) and the FCFS position are each unique: the database itself refuses
            // a second row for a retried request or a second submission with an already-used sequence number.
            e.HasIndex(x => x.SubmissionGuid).IsUnique();
            e.HasIndex(x => x.FcfsSequence).IsUnique();
            e.HasIndex(x => new { x.Status, x.FcfsSequence });
            e.HasIndex(x => x.RoomId);
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.Status, x.SubmittedAtUtc });
            e.HasIndex(x => x.SubmittedAtUtc);
            e.HasIndex(x => x.OperatorId);
            e.HasIndex(x => x.DeviceId);
            e.HasOne<Operator>().WithMany().HasForeignKey(x => x.OperatorId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.TradeId, x.Status, x.FcfsSequence });
            e.HasOne<Trade>().WithMany().HasForeignKey(x => x.TradeId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Trade>(e =>
        {
            e.ToTable("Trades");
            e.Ignore(x => x.Fields);
            e.Ignore(x => x.Label);
            e.Property(x => x.Name).HasMaxLength(TradeFields.MaxNameLength).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.FieldsJson).HasMaxLength(20_000).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(100);
            e.Property(x => x.StartedBy).HasMaxLength(100);
            e.Property(x => x.ClosedBy).HasMaxLength(100);
            // One trade at a time, enforced by the database: at most one Running row.
            e.HasIndex(x => x.Status, "UX_Trades_OneRunning").IsUnique().HasFilter("\"Status\" = 'Running'");
        });

        b.Entity<DeviceEvent>(e =>
        {
            e.ToTable("DeviceEvents");
            e.Property(x => x.EventType).HasConversion<string>().HasMaxLength(40);
            e.Property(x => x.Details).HasMaxLength(2000);
            e.HasIndex(x => x.TimestampUtc);
            e.HasIndex(x => x.DeviceId);
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<AppSetting>(e =>
        {
            e.ToTable("ApplicationSettings");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
        });

        b.Entity<DeviceAssignment>(e =>
        {
            e.ToTable("DeviceAssignmentHistory");
            e.HasIndex(x => x.DeviceId);
            e.HasIndex(x => x.OperatorId);
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Operator>().WithMany().HasForeignKey(x => x.OperatorId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<AuditEntry>(e =>
        {
            e.ToTable("AuditLog");
            e.HasIndex(x => x.TimestampUtc);
        });

        b.Entity<Room>(e =>
        {
            e.ToTable("Rooms");
            e.Property(x => x.Code).HasMaxLength(20).IsRequired().UseCollation("NOCASE");
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.HasIndex(x => x.Code).IsUnique();
        });

        b.Entity<OperatorCredential>(e =>
        {
            e.ToTable("OperatorCredentials");
            e.HasKey(x => x.OperatorId);
            e.Property(x => x.PinHash).HasMaxLength(200);
            e.Property(x => x.IssuedBy).HasMaxLength(100);
            e.HasOne<Operator>().WithOne().HasForeignKey<OperatorCredential>(x => x.OperatorId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<OperatorSession>(e =>
        {
            e.ToTable("OperatorSessions");
            e.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.CsrfToken).HasMaxLength(64).IsRequired();
            e.Property(x => x.DeviceKeyHash).HasMaxLength(64);
            e.Property(x => x.UserAgent).HasMaxLength(300);
            e.Property(x => x.RemoteIp).HasMaxLength(64);
            e.Property(x => x.EndReason).HasMaxLength(200);
            e.Property(x => x.EndedBy).HasMaxLength(100);
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => x.TokenHash).IsUnique();
            // Strict single-session rule, enforced by the database: at most one Active session per operator.
            e.HasIndex(x => x.OperatorId).IsUnique().HasFilter("\"State\" = 'Active'").HasDatabaseName("UX_OperatorSessions_OneActivePerOperator");
            e.HasIndex(x => new { x.OperatorId, x.CreatedAtUtc });
            e.HasIndex(x => x.State);
            e.HasOne<Operator>().WithMany().HasForeignKey(x => x.OperatorId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Room>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<AdminUser>(e =>
        {
            e.ToTable("AdminUsers");
            e.Property(x => x.UserName).HasMaxLength(50).IsRequired().UseCollation("NOCASE");
            e.Property(x => x.DisplayName).HasMaxLength(100);
            e.Property(x => x.PasswordHash).HasMaxLength(200).IsRequired();
            e.Property(x => x.Role).HasMaxLength(20).IsRequired();
            e.HasIndex(x => x.UserName).IsUnique();
        });

        b.Entity<AdminSession>(e =>
        {
            e.ToTable("AdminSessions");
            e.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.CsrfToken).HasMaxLength(64).IsRequired();
            e.Property(x => x.ClientKind).HasMaxLength(20);
            e.Property(x => x.RemoteIp).HasMaxLength(64);
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.AdminUserId);
            e.HasOne<AdminUser>().WithMany().HasForeignKey(x => x.AdminUserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<LoginAttempt>(e =>
        {
            e.ToTable("LoginAttempts");
            e.Property(x => x.Kind).HasMaxLength(20);
            e.Property(x => x.RoomCode).HasMaxLength(40);
            e.Property(x => x.Identifier).HasMaxLength(60);
            e.Property(x => x.Reason).HasMaxLength(200);
            e.Property(x => x.RemoteIp).HasMaxLength(64);
            e.Property(x => x.UserAgent).HasMaxLength(300);
            e.HasIndex(x => x.AtUtc);
            e.HasIndex(x => x.OperatorId);
        });

        b.Entity<SubmissionAuditEvent>(e =>
        {
            e.ToTable("SubmissionAuditEvents");
            e.Property(x => x.EventType).HasMaxLength(40).IsRequired();
            e.Property(x => x.Actor).HasMaxLength(100);
            e.Property(x => x.Details).HasMaxLength(1000);
            e.HasIndex(x => x.SubmissionId);
            e.HasIndex(x => x.RequestId);
            e.HasIndex(x => x.AtUtc);
        });

        b.Entity<SequenceCounter>(e =>
        {
            e.ToTable("SequenceCounters");
            e.HasKey(x => x.Name);
            e.Property(x => x.Name).HasMaxLength(50);
        });

        // All DateTime values are stored as UTC and come back marked as UTC.
        var utc = new ValueConverter<DateTime, DateTime>(v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(), v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        var utcNullable = new ValueConverter<DateTime?, DateTime?>(
            v => v.HasValue ? (v.Value.Kind == DateTimeKind.Utc ? v : v.Value.ToUniversalTime()) : v,
            v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
        foreach (var entity in b.Model.GetEntityTypes())
            foreach (var prop in entity.GetProperties())
            {
                if (prop.ClrType == typeof(DateTime)) prop.SetValueConverter(utc);
                else if (prop.ClrType == typeof(DateTime?)) prop.SetValueConverter(utcNullable);
            }
    }
}
