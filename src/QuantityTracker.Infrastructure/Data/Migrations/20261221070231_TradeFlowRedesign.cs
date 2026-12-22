using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuantityTracker.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class TradeFlowRedesign : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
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
                name: "AdminUsers");

            migrationBuilder.DropTable(
                name: "Rooms");

            migrationBuilder.DropIndex(
                name: "UX_Trades_OneRunning",
                table: "Trades");

            migrationBuilder.DropIndex(
                name: "IX_Submissions_RoomId",
                table: "Submissions");

            migrationBuilder.DropIndex(
                name: "IX_Operators_RoomId",
                table: "Operators");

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

            // ---- Trades: Draft/Running/Closed with names and fields → Open/Submitted, named automatically.
            // Drafts never had entries and are removed. The running trade stays open (its entries are accepted when it is
            // submitted). Ended trades become Submitted at the time they were ended.
            migrationBuilder.Sql("DELETE FROM \"Trades\" WHERE \"Status\" = 'Draft' AND \"Id\" NOT IN (SELECT \"TradeId\" FROM \"Submissions\" WHERE \"TradeId\" IS NOT NULL);");
            migrationBuilder.Sql("UPDATE \"Trades\" SET \"Status\" = CASE WHEN \"Status\" = 'Running' THEN 'Open' ELSE 'Submitted' END;");

            migrationBuilder.AddColumn<DateTime>(
                name: "OpenedAtUtc",
                table: "Trades",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<DateTime>(
                name: "SubmittedAtUtc",
                table: "Trades",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SubmittedBy",
                table: "Trades",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "NameIndex",
                table: "Trades",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "NamingKey",
                table: "Trades",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "");

            migrationBuilder.Sql(
                "UPDATE \"Trades\" SET \"OpenedAtUtc\" = COALESCE(\"StartedAtUtc\", \"CreatedAtUtc\"), " +
                "\"SubmittedAtUtc\" = CASE WHEN \"Status\" = 'Submitted' THEN COALESCE(\"ClosedAtUtc\", \"StartedAtUtc\", \"CreatedAtUtc\") END, " +
                "\"SubmittedBy\" = CASE WHEN \"Status\" = 'Submitted' THEN COALESCE(\"ClosedBy\", \"StartedBy\", \"CreatedBy\") END;");

            migrationBuilder.DropColumn(name: "ClosedAtUtc", table: "Trades");
            migrationBuilder.DropColumn(name: "ClosedBy", table: "Trades");
            migrationBuilder.DropColumn(name: "CreatedAtUtc", table: "Trades");
            migrationBuilder.DropColumn(name: "CreatedBy", table: "Trades");
            migrationBuilder.DropColumn(name: "FieldsJson", table: "Trades");
            migrationBuilder.DropColumn(name: "StartedAtUtc", table: "Trades");
            migrationBuilder.DropColumn(name: "StartedBy", table: "Trades");

            migrationBuilder.CreateIndex(
                name: "IX_Trades_SubmittedAtUtc",
                table: "Trades",
                column: "SubmittedAtUtc");

            migrationBuilder.CreateIndex(
                name: "UX_Trades_OneOpen",
                table: "Trades",
                column: "Status",
                unique: true,
                filter: "\"Status\" = 'Open'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Network mode and the named trades with custom fields are gone for good. To go back, restore the
            // pre-upgrade backup instead (Settings → Restore from backup).
            throw new NotSupportedException("Downgrading from the trade-flow redesign is not supported. Restore a backup taken before the upgrade.");
        }
    }
}
