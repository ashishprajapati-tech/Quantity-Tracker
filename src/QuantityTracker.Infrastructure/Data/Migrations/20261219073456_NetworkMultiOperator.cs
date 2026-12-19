using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuantityTracker.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class NetworkMultiOperator : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "FcfsSequence",
                table: "Submissions",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "RoomId",
                table: "Submissions",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SessionId",
                table: "Submissions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceType",
                table: "Submissions",
                type: "TEXT",
                maxLength: 20,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "RoomId",
                table: "Operators",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AdminUsers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    UserName = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false, collation: "NOCASE"),
                    DisplayName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    PasswordHash = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Role = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    FailedAttempts = table.Column<int>(type: "INTEGER", nullable: false),
                    LockedUntilUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastLoginAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdminUsers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "LoginAttempts",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    RoomCode = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true),
                    Identifier = table.Column<string>(type: "TEXT", maxLength: 60, nullable: true),
                    OperatorId = table.Column<int>(type: "INTEGER", nullable: true),
                    AdminUserId = table.Column<int>(type: "INTEGER", nullable: true),
                    Succeeded = table.Column<bool>(type: "INTEGER", nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    RemoteIp = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UserAgent = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LoginAttempts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "OperatorCredentials",
                columns: table => new
                {
                    OperatorId = table.Column<int>(type: "INTEGER", nullable: false),
                    PinHash = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    IssuedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    IssuedBy = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FailedAttempts = table.Column<int>(type: "INTEGER", nullable: false),
                    LockedUntilUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LoginDisabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    RevokedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastLoginAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperatorCredentials", x => x.OperatorId);
                    table.ForeignKey(
                        name: "FK_OperatorCredentials_Operators_OperatorId",
                        column: x => x.OperatorId,
                        principalTable: "Operators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Rooms",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Code = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false, collation: "NOCASE"),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Rooms", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SequenceCounters",
                columns: table => new
                {
                    Name = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    LastValue = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SequenceCounters", x => x.Name);
                });

            migrationBuilder.CreateTable(
                name: "SubmissionAuditEvents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SubmissionId = table.Column<long>(type: "INTEGER", nullable: true),
                    FcfsSequence = table.Column<long>(type: "INTEGER", nullable: true),
                    RequestId = table.Column<Guid>(type: "TEXT", nullable: false),
                    EventType = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    AtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Actor = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Details = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SubmissionAuditEvents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AdminSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AdminUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    TokenHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    CsrfToken = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ClientKind = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    RemoteIp = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastSeenAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    State = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdminSessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AdminSessions_AdminUsers_AdminUserId",
                        column: x => x.AdminUserId,
                        principalTable: "AdminUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OperatorSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OperatorId = table.Column<int>(type: "INTEGER", nullable: false),
                    RoomId = table.Column<int>(type: "INTEGER", nullable: false),
                    TokenHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    CsrfToken = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    DeviceKeyHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UserAgent = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    RemoteIp = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastSeenAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    EndReason = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    EndedBy = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    State = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperatorSessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OperatorSessions_Operators_OperatorId",
                        column: x => x.OperatorId,
                        principalTable: "Operators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OperatorSessions_Rooms_RoomId",
                        column: x => x.RoomId,
                        principalTable: "Rooms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            // ---- Preserve existing production data -------------------------------------------------------------
            // Existing rows were written by the single desktop writer in Id order, which is their commit order, so
            // Id is a correct FCFS position for them. Backfill BEFORE the unique index is created.
            migrationBuilder.Sql("UPDATE \"Submissions\" SET \"FcfsSequence\" = \"Id\" WHERE \"FcfsSequence\" = 0;");
            migrationBuilder.Sql("UPDATE \"Submissions\" SET \"SourceType\" = 'Desktop' WHERE \"SourceType\" = '' OR \"SourceType\" IS NULL;");
            migrationBuilder.Sql("INSERT INTO \"SequenceCounters\" (\"Name\", \"LastValue\") SELECT 'Submissions', COALESCE(MAX(\"FcfsSequence\"), 0) FROM \"Submissions\";");

            migrationBuilder.CreateIndex(
                name: "IX_Submissions_FcfsSequence",
                table: "Submissions",
                column: "FcfsSequence",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Submissions_RoomId",
                table: "Submissions",
                column: "RoomId");

            migrationBuilder.CreateIndex(
                name: "IX_Submissions_Status_FcfsSequence",
                table: "Submissions",
                columns: new[] { "Status", "FcfsSequence" });

            migrationBuilder.CreateIndex(
                name: "IX_Operators_RoomId",
                table: "Operators",
                column: "RoomId");

            migrationBuilder.CreateIndex(
                name: "IX_AdminSessions_AdminUserId",
                table: "AdminSessions",
                column: "AdminUserId");

            migrationBuilder.CreateIndex(
                name: "IX_AdminSessions_TokenHash",
                table: "AdminSessions",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AdminUsers_UserName",
                table: "AdminUsers",
                column: "UserName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LoginAttempts_AtUtc",
                table: "LoginAttempts",
                column: "AtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_LoginAttempts_OperatorId",
                table: "LoginAttempts",
                column: "OperatorId");

            migrationBuilder.CreateIndex(
                name: "IX_OperatorSessions_OperatorId_CreatedAtUtc",
                table: "OperatorSessions",
                columns: new[] { "OperatorId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_OperatorSessions_RoomId",
                table: "OperatorSessions",
                column: "RoomId");

            migrationBuilder.CreateIndex(
                name: "IX_OperatorSessions_State",
                table: "OperatorSessions",
                column: "State");

            migrationBuilder.CreateIndex(
                name: "IX_OperatorSessions_TokenHash",
                table: "OperatorSessions",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_OperatorSessions_OneActivePerOperator",
                table: "OperatorSessions",
                column: "OperatorId",
                unique: true,
                filter: "\"State\" = 'Active'");

            migrationBuilder.CreateIndex(
                name: "IX_Rooms_Code",
                table: "Rooms",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SubmissionAuditEvents_AtUtc",
                table: "SubmissionAuditEvents",
                column: "AtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_SubmissionAuditEvents_RequestId",
                table: "SubmissionAuditEvents",
                column: "RequestId");

            migrationBuilder.CreateIndex(
                name: "IX_SubmissionAuditEvents_SubmissionId",
                table: "SubmissionAuditEvents",
                column: "SubmissionId");

            migrationBuilder.AddForeignKey(
                name: "FK_Operators_Rooms_RoomId",
                table: "Operators",
                column: "RoomId",
                principalTable: "Rooms",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Submissions_Rooms_RoomId",
                table: "Submissions",
                column: "RoomId",
                principalTable: "Rooms",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Operators_Rooms_RoomId",
                table: "Operators");

            migrationBuilder.DropForeignKey(
                name: "FK_Submissions_Rooms_RoomId",
                table: "Submissions");

            migrationBuilder.DropTable(
                name: "AdminSessions");

            migrationBuilder.DropTable(
                name: "LoginAttempts");

            migrationBuilder.DropTable(
                name: "OperatorCredentials");

            migrationBuilder.DropTable(
                name: "OperatorSessions");

            migrationBuilder.DropTable(
                name: "SequenceCounters");

            migrationBuilder.DropTable(
                name: "SubmissionAuditEvents");

            migrationBuilder.DropTable(
                name: "AdminUsers");

            migrationBuilder.DropTable(
                name: "Rooms");

            migrationBuilder.DropIndex(
                name: "IX_Submissions_FcfsSequence",
                table: "Submissions");

            migrationBuilder.DropIndex(
                name: "IX_Submissions_RoomId",
                table: "Submissions");

            migrationBuilder.DropIndex(
                name: "IX_Submissions_Status_FcfsSequence",
                table: "Submissions");

            migrationBuilder.DropIndex(
                name: "IX_Operators_RoomId",
                table: "Operators");

            migrationBuilder.DropColumn(
                name: "FcfsSequence",
                table: "Submissions");

            migrationBuilder.DropColumn(
                name: "RoomId",
                table: "Submissions");

            migrationBuilder.DropColumn(
                name: "SessionId",
                table: "Submissions");

            migrationBuilder.DropColumn(
                name: "SourceType",
                table: "Submissions");

            migrationBuilder.DropColumn(
                name: "RoomId",
                table: "Operators");
        }
    }
}
