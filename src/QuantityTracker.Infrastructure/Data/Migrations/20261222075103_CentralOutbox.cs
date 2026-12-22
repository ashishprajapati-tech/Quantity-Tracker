using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuantityTracker.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class CentralOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CentralError",
                table: "Submissions",
                type: "TEXT",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CentralLate",
                table: "Submissions",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "CentralSequence",
                table: "Submissions",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CentralState",
                table: "Submissions",
                type: "TEXT",
                maxLength: 20,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Submissions_CentralState_FcfsSequence",
                table: "Submissions",
                columns: new[] { "CentralState", "FcfsSequence" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Submissions_CentralState_FcfsSequence",
                table: "Submissions");

            migrationBuilder.DropColumn(
                name: "CentralError",
                table: "Submissions");

            migrationBuilder.DropColumn(
                name: "CentralLate",
                table: "Submissions");

            migrationBuilder.DropColumn(
                name: "CentralSequence",
                table: "Submissions");

            migrationBuilder.DropColumn(
                name: "CentralState",
                table: "Submissions");
        }
    }
}
