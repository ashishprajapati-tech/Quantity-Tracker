using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuantityTracker.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ApplicationSettings",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Value = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApplicationSettings", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "AuditLog",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TimestampUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    User = table.Column<string>(type: "TEXT", nullable: false),
                    Action = table.Column<string>(type: "TEXT", nullable: false),
                    EntityType = table.Column<string>(type: "TEXT", nullable: false),
                    EntityId = table.Column<string>(type: "TEXT", nullable: true),
                    Details = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuditLog", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Operators",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    EmployeeCode = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Location = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Operators", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Devices",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    LogicalDeviceId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    FriendlyName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    RawInputDeviceName = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    PnpInstanceId = table.Column<string>(type: "TEXT", maxLength: 400, nullable: true),
                    UsbDeviceInstanceId = table.Column<string>(type: "TEXT", maxLength: 400, nullable: true),
                    HardwareId = table.Column<string>(type: "TEXT", maxLength: 400, nullable: true),
                    VendorId = table.Column<string>(type: "TEXT", maxLength: 8, nullable: true),
                    ProductId = table.Column<string>(type: "TEXT", maxLength: 8, nullable: true),
                    SerialNumber = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    UsbLocationPath = table.Column<string>(type: "TEXT", maxLength: 400, nullable: true),
                    UsbLocationInfo = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    ContainerId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    HubLabel = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    PortLabel = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    Location = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    AssignedOperatorId = table.Column<int>(type: "INTEGER", nullable: true),
                    BindingMode = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    ConnectionStatus = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    LastSeenAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    IsRetired = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Devices", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Devices_Operators_AssignedOperatorId",
                        column: x => x.AssignedOperatorId,
                        principalTable: "Operators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DeviceAssignmentHistory",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    DeviceId = table.Column<int>(type: "INTEGER", nullable: false),
                    OperatorId = table.Column<int>(type: "INTEGER", nullable: true),
                    OperatorNameSnapshot = table.Column<string>(type: "TEXT", nullable: true),
                    LogicalDeviceIdSnapshot = table.Column<string>(type: "TEXT", nullable: true),
                    FromUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ToUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ChangedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeviceAssignmentHistory", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DeviceAssignmentHistory_Devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "Devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DeviceAssignmentHistory_Operators_OperatorId",
                        column: x => x.OperatorId,
                        principalTable: "Operators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DeviceEvents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    DeviceId = table.Column<int>(type: "INTEGER", nullable: true),
                    EventType = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    TimestampUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Details = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeviceEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DeviceEvents_Devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "Devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "Submissions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SubmissionGuid = table.Column<Guid>(type: "TEXT", nullable: false),
                    OperatorId = table.Column<int>(type: "INTEGER", nullable: true),
                    OperatorNameSnapshot = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    OperatorCodeSnapshot = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    DeviceId = table.Column<int>(type: "INTEGER", nullable: true),
                    LogicalDeviceIdSnapshot = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    LocationSnapshot = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    HubPortSnapshot = table.Column<string>(type: "TEXT", maxLength: 110, nullable: true),
                    UsbLocationSnapshot = table.Column<string>(type: "TEXT", maxLength: 400, nullable: true),
                    Quantity = table.Column<int>(type: "INTEGER", nullable: false),
                    SubmittedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    ProcessedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ProcessedBy = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Submissions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Submissions_Devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "Devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Submissions_Operators_OperatorId",
                        column: x => x.OperatorId,
                        principalTable: "Operators",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AuditLog_TimestampUtc",
                table: "AuditLog",
                column: "TimestampUtc");

            migrationBuilder.CreateIndex(
                name: "IX_DeviceAssignmentHistory_DeviceId",
                table: "DeviceAssignmentHistory",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_DeviceAssignmentHistory_OperatorId",
                table: "DeviceAssignmentHistory",
                column: "OperatorId");

            migrationBuilder.CreateIndex(
                name: "IX_DeviceEvents_DeviceId",
                table: "DeviceEvents",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_DeviceEvents_TimestampUtc",
                table: "DeviceEvents",
                column: "TimestampUtc");

            migrationBuilder.CreateIndex(
                name: "IX_Devices_AssignedOperatorId",
                table: "Devices",
                column: "AssignedOperatorId",
                unique: true,
                filter: "\"AssignedOperatorId\" IS NOT NULL AND \"IsRetired\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_Devices_LogicalDeviceId",
                table: "Devices",
                column: "LogicalDeviceId",
                unique: true,
                filter: "\"IsRetired\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_Devices_UsbLocationPath",
                table: "Devices",
                column: "UsbLocationPath",
                unique: true,
                filter: "\"UsbLocationPath\" IS NOT NULL AND \"IsRetired\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_Operators_EmployeeCode",
                table: "Operators",
                column: "EmployeeCode",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Submissions_DeviceId",
                table: "Submissions",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_Submissions_OperatorId",
                table: "Submissions",
                column: "OperatorId");

            migrationBuilder.CreateIndex(
                name: "IX_Submissions_Status_SubmittedAtUtc",
                table: "Submissions",
                columns: new[] { "Status", "SubmittedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_Submissions_SubmissionGuid",
                table: "Submissions",
                column: "SubmissionGuid",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Submissions_SubmittedAtUtc",
                table: "Submissions",
                column: "SubmittedAtUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ApplicationSettings");

            migrationBuilder.DropTable(
                name: "AuditLog");

            migrationBuilder.DropTable(
                name: "DeviceAssignmentHistory");

            migrationBuilder.DropTable(
                name: "DeviceEvents");

            migrationBuilder.DropTable(
                name: "Submissions");

            migrationBuilder.DropTable(
                name: "Devices");

            migrationBuilder.DropTable(
                name: "Operators");
        }
    }
}
