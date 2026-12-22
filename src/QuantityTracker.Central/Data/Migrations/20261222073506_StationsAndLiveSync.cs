using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace QuantityTracker.Central.Data.Migrations
{
    /// <inheritdoc />
    public partial class StationsAndLiveSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Entries_Sequence",
                table: "Entries");

            migrationBuilder.AddColumn<long>(
                name: "LastSequence",
                table: "TradeGroups",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "TradeGroupId",
                table: "Entries",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "RegistrationCodes",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    CodeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RoomId = table.Column<int>(type: "integer", nullable: false),
                    CreatedBy = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UsedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    StationId = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RegistrationCodes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RegistrationCodes_Rooms_RoomId",
                        column: x => x.RoomId,
                        principalTable: "Rooms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RegistrationCodes_Stations_StationId",
                        column: x => x.StationId,
                        principalTable: "Stations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Entries_TradeGroupId_Sequence",
                table: "Entries",
                columns: new[] { "TradeGroupId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RegistrationCodes_CodeHash",
                table: "RegistrationCodes",
                column: "CodeHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RegistrationCodes_RoomId",
                table: "RegistrationCodes",
                column: "RoomId");

            migrationBuilder.CreateIndex(
                name: "IX_RegistrationCodes_StationId",
                table: "RegistrationCodes",
                column: "StationId");

            migrationBuilder.AddForeignKey(
                name: "FK_Entries_TradeGroups_TradeGroupId",
                table: "Entries",
                column: "TradeGroupId",
                principalTable: "TradeGroups",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Entries_TradeGroups_TradeGroupId",
                table: "Entries");

            migrationBuilder.DropTable(
                name: "RegistrationCodes");

            migrationBuilder.DropIndex(
                name: "IX_Entries_TradeGroupId_Sequence",
                table: "Entries");

            migrationBuilder.DropColumn(
                name: "LastSequence",
                table: "TradeGroups");

            migrationBuilder.DropColumn(
                name: "TradeGroupId",
                table: "Entries");

            migrationBuilder.CreateIndex(
                name: "IX_Entries_Sequence",
                table: "Entries",
                column: "Sequence",
                unique: true);
        }
    }
}
