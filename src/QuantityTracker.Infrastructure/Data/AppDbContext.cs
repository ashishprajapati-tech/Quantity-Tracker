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
            e.Property(x => x.CentralState).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.CentralError).HasMaxLength(300);
            e.HasIndex(x => new { x.CentralState, x.FcfsSequence });
            // The request identity (idempotency key) and the FCFS position are each unique: the database itself refuses
            // a second row for a retried request or a second submission with an already-used sequence number.
            e.HasIndex(x => x.SubmissionGuid).IsUnique();
            e.HasIndex(x => x.FcfsSequence).IsUnique();
            e.HasIndex(x => new { x.Status, x.FcfsSequence });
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
            e.Ignore(x => x.Label);
            e.Property(x => x.Name).HasMaxLength(TradeNames.MaxNameLength).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.NamingKey).HasMaxLength(32).IsRequired();
            e.Property(x => x.SubmittedBy).HasMaxLength(100);
            // Exactly one open trade, enforced by the database: at most one Open row (the code opens one when there is none).
            e.HasIndex(x => x.Status, "UX_Trades_OneOpen").IsUnique().HasFilter("\"Status\" = 'Open'");
            e.HasIndex(x => x.SubmittedAtUtc);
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
