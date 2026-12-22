using Microsoft.EntityFrameworkCore;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Live;
using QuantityTracker.Central.Security;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Central.Services;

public sealed record RegistrationCodeView(string Code, int RoomId, DateTime ExpiresAtUtc);
public sealed record StationView(int Id, int RoomId, string PcName, StationStatus Status, string RegisteredBy, DateTime CreatedAtUtc,
    DateTime? LastSeenUtc, bool Online);

/// <summary>Registering, listing and revoking station PCs (WP04, US03).</summary>
public sealed class StationService(CentralDbContext db, AuditService audit, StationPresence presence, TimeProvider clock)
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(30);
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>A one-time code for a room. It is shown to the admin once; only its hash is kept.</summary>
    public async Task<RegistrationCodeView> IssueCodeAsync(Actor a, int roomId, CancellationToken ct = default)
    {
        var room = await db.Rooms.FindAsync([roomId], ct) ?? throw new NotFoundException("Room not found.");
        if (!Access.CanManageRoomsOf(a, room.RegionId)) throw new ForbiddenException("You can register PCs only for rooms in your own region.");
        if (room.Status != RecordStatus.Active) throw new DomainValidationException("The room is retired.");

        var code = StationKeys.NewCode();
        var row = new RegistrationCode
        {
            CodeHash = StationKeys.Hash(StationKeys.NormalizeCode(code)),
            RoomId = room.Id,
            CreatedBy = a.Email,
            CreatedAtUtc = Now,
            ExpiresAtUtc = Now + CodeLifetime,
        };
        db.RegistrationCodes.Add(row);
        audit.Add(a, "station.code-issued", $"room:{room.Id}", null, new { row.ExpiresAtUtc }, room.RegionId);
        await db.SaveChangesAsync(ct);
        return new RegistrationCodeView(code, room.Id, row.ExpiresAtUtc);
    }

    /// <summary>A PC trades a valid code for its own key. The code is used up in the same transaction.</summary>
    public async Task<RegisterStationResponse> RegisterAsync(RegisterStationRequest request, CancellationToken ct = default)
    {
        var pcName = (request.PcName ?? "").Trim();
        if (pcName.Length is 0 or > 80) throw new DomainValidationException("The PC name is missing or too long.");
        var hash = StationKeys.Hash(StationKeys.NormalizeCode(request.Code));

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = Now;
        // Claim the code atomically: of two PCs using the same code at once, only one updates the row.
        var claimed = await db.RegistrationCodes
            .Where(c => c.CodeHash == hash && c.UsedAtUtc == null && c.ExpiresAtUtc > now)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAtUtc, now), ct);
        if (claimed == 0) throw new DomainValidationException("This code is wrong, used or expired. Ask an admin for a new one.");

        var code = await db.RegistrationCodes.SingleAsync(c => c.CodeHash == hash, ct);
        var room = await db.Rooms.SingleAsync(r => r.Id == code.RoomId, ct);
        if (room.Status != RecordStatus.Active) throw new DomainValidationException("The room is retired.");

        var station = new Station { RoomId = room.Id, PcName = pcName, RegisteredBy = code.CreatedBy, CreatedAtUtc = now };
        db.Stations.Add(station);
        await db.SaveChangesAsync(ct);
        var key = StationKeys.NewKey(station.Id);
        station.KeyHash = StationKeys.Hash(key);
        code.StationId = station.Id;
        audit.Add($"station:{station.Id}", pcName, "station.registered", $"station:{station.Id}", null,
            new { station.RoomId, station.PcName, codeIssuedBy = code.CreatedBy }, room.RegionId);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new RegisterStationResponse(station.Id, key, room.Id, room.Name, room.RegionId);
    }

    public async Task<IReadOnlyList<StationView>> ListAsync(Actor a, CancellationToken ct = default)
    {
        var q = from s in db.Stations.AsNoTracking()
                join r in db.Rooms.AsNoTracking() on s.RoomId equals r.Id
                select new { s, r.RegionId };
        q = a.Role switch
        {
            Role.Global => q,
            Role.Region => q.Where(x => x.RegionId == a.RegionId),
            _ => q.Where(x => x.s.RoomId == a.RoomId),
        };
        var rows = await q.OrderBy(x => x.s.RoomId).ThenBy(x => x.s.PcName).ToListAsync(ct);
        return rows.Select(x => ToView(x.s)).ToList();
    }

    /// <summary>Revokes a PC: its key stops working and any open connection is cut (US03 AC03).</summary>
    public async Task<StationView> RevokeAsync(Actor a, int id, CancellationToken ct = default)
    {
        var station = await db.Stations.FindAsync([id], ct) ?? throw new NotFoundException("Station not found.");
        var room = await db.Rooms.SingleAsync(r => r.Id == station.RoomId, ct);
        if (!Access.CanManageRoomsOf(a, room.RegionId)) throw new ForbiddenException("You can revoke PCs only in your own region.");
        if (station.Status == StationStatus.Revoked) return ToView(station);
        station.Status = StationStatus.Revoked;
        audit.Add(a, "station.revoked", $"station:{id}", new { status = StationStatus.Active }, new { status = StationStatus.Revoked }, room.RegionId);
        await db.SaveChangesAsync(ct);
        presence.Abort(id);
        return ToView(station);
    }

    private StationView ToView(Station s) =>
        new(s.Id, s.RoomId, s.PcName, s.Status, s.RegisteredBy, s.CreatedAtUtc, s.LastSeenUtc, presence.IsOnline(s.Id) && s.Status == StationStatus.Active);
}
