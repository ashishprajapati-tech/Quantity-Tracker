using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace QuantityTracker.Central.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReportsAndImport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ImportedEntries",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SubmissionGuid = table.Column<Guid>(type: "uuid", nullable: false),
                    RoomId = table.Column<int>(type: "integer", nullable: false),
                    StationId = table.Column<int>(type: "integer", nullable: false),
                    PcName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    LocalSequence = table.Column<long>(type: "bigint", nullable: false),
                    TradeName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    NumpadId = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    OperatorName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Quantity = table.Column<int>(type: "integer", nullable: false),
                    TypedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ImportedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ImportedEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ImportedEntries_Rooms_RoomId",
                        column: x => x.RoomId,
                        principalTable: "Rooms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ImportedEntries_Stations_StationId",
                        column: x => x.StationId,
                        principalTable: "Stations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ImportedEntries_RoomId_TypedAtUtc",
                table: "ImportedEntries",
                columns: new[] { "RoomId", "TypedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ImportedEntries_StationId",
                table: "ImportedEntries",
                column: "StationId");

            migrationBuilder.CreateIndex(
                name: "IX_ImportedEntries_SubmissionGuid",
                table: "ImportedEntries",
                column: "SubmissionGuid",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ImportedEntries");
        }
    }
}
