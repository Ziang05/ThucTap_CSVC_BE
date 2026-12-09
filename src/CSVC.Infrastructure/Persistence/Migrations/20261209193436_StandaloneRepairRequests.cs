using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CSVC.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StandaloneRepairRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "repair_assigned_at",
                table: "device_damage_sessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "repair_assigned_by_account_id",
                table: "device_damage_sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "repair_assignee_account_id",
                table: "device_damage_sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "repair_request_line_id",
                table: "device_damage_sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "repair_requests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Code = table.Column<string>(type: "character varying(37)", maxLength: 37, nullable: false),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    DepartmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedById = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ClosedById = table.Column<Guid>(type: "uuid", nullable: true),
                    ClosedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CloseReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repair_requests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_repair_requests_accounts_ClosedById",
                        column: x => x.ClosedById,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_requests_accounts_CreatedById",
                        column: x => x.CreatedById,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_requests_departments_DepartmentId",
                        column: x => x.DepartmentId,
                        principalTable: "departments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "repair_request_lines",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Stopped = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repair_request_lines", x => x.Id);
                    table.UniqueConstraint("AK_repair_request_lines_Id_DeviceId", x => new { x.Id, x.DeviceId });
                    table.ForeignKey(
                        name: "FK_repair_request_lines_devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "devices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_request_lines_repair_requests_RequestId",
                        column: x => x.RequestId,
                        principalTable: "repair_requests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "repair_request_attempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    LineId = table.Column<Guid>(type: "uuid", nullable: false),
                    DamageSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    Number = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repair_request_attempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_repair_request_attempts_device_damage_sessions_DamageSessio~",
                        column: x => x.DamageSessionId,
                        principalTable: "device_damage_sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_request_attempts_repair_request_lines_LineId",
                        column: x => x.LineId,
                        principalTable: "repair_request_lines",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_request_attempts_service_orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "service_orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_device_damage_sessions_repair_assigned_by_account_id",
                table: "device_damage_sessions",
                column: "repair_assigned_by_account_id");

            migrationBuilder.CreateIndex(
                name: "IX_device_damage_sessions_repair_assignee_account_id",
                table: "device_damage_sessions",
                column: "repair_assignee_account_id");

            migrationBuilder.CreateIndex(
                name: "IX_device_damage_sessions_repair_request_line_id",
                table: "device_damage_sessions",
                column: "repair_request_line_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_device_damage_sessions_repair_request_line_id_device_id",
                table: "device_damage_sessions",
                columns: new[] { "repair_request_line_id", "device_id" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_damage_session_repair_assignment",
                table: "device_damage_sessions",
                sql: "(repair_request_line_id IS NULL AND repair_assignee_account_id IS NULL\n    AND repair_assigned_by_account_id IS NULL AND repair_assigned_at IS NULL)\nOR (repair_request_line_id IS NOT NULL AND repair_assignee_account_id IS NOT NULL\n    AND repair_assigned_by_account_id IS NOT NULL AND repair_assigned_at IS NOT NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_repair_request_attempts_DamageSessionId",
                table: "repair_request_attempts",
                column: "DamageSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_repair_request_attempts_LineId_Number",
                table: "repair_request_attempts",
                columns: new[] { "LineId", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_repair_request_attempts_OrderId",
                table: "repair_request_attempts",
                column: "OrderId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_repair_request_lines_DeviceId",
                table: "repair_request_lines",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_repair_request_lines_RequestId_DeviceId",
                table: "repair_request_lines",
                columns: new[] { "RequestId", "DeviceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_ClosedById",
                table: "repair_requests",
                column: "ClosedById");

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_Code",
                table: "repair_requests",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_CreatedById",
                table: "repair_requests",
                column: "CreatedById");

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_DepartmentId",
                table: "repair_requests",
                column: "DepartmentId");

            migrationBuilder.AddForeignKey(
                name: "FK_device_damage_sessions_accounts_repair_assigned_by_account_~",
                table: "device_damage_sessions",
                column: "repair_assigned_by_account_id",
                principalTable: "accounts",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_device_damage_sessions_accounts_repair_assignee_account_id",
                table: "device_damage_sessions",
                column: "repair_assignee_account_id",
                principalTable: "accounts",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_device_damage_sessions_repair_request_lines_repair_request_~",
                table: "device_damage_sessions",
                columns: new[] { "repair_request_line_id", "device_id" },
                principalTable: "repair_request_lines",
                principalColumns: new[] { "Id", "DeviceId" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_device_damage_sessions_accounts_repair_assigned_by_account_~",
                table: "device_damage_sessions");

            migrationBuilder.DropForeignKey(
                name: "FK_device_damage_sessions_accounts_repair_assignee_account_id",
                table: "device_damage_sessions");

            migrationBuilder.DropForeignKey(
                name: "FK_device_damage_sessions_repair_request_lines_repair_request_~",
                table: "device_damage_sessions");

            migrationBuilder.DropTable(
                name: "repair_request_attempts");

            migrationBuilder.DropTable(
                name: "repair_request_lines");

            migrationBuilder.DropTable(
                name: "repair_requests");

            migrationBuilder.DropIndex(
                name: "IX_device_damage_sessions_repair_assigned_by_account_id",
                table: "device_damage_sessions");

            migrationBuilder.DropIndex(
                name: "IX_device_damage_sessions_repair_assignee_account_id",
                table: "device_damage_sessions");

            migrationBuilder.DropIndex(
                name: "IX_device_damage_sessions_repair_request_line_id",
                table: "device_damage_sessions");

            migrationBuilder.DropIndex(
                name: "IX_device_damage_sessions_repair_request_line_id_device_id",
                table: "device_damage_sessions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_damage_session_repair_assignment",
                table: "device_damage_sessions");

            migrationBuilder.DropColumn(
                name: "repair_assigned_at",
                table: "device_damage_sessions");

            migrationBuilder.DropColumn(
                name: "repair_assigned_by_account_id",
                table: "device_damage_sessions");

            migrationBuilder.DropColumn(
                name: "repair_assignee_account_id",
                table: "device_damage_sessions");

            migrationBuilder.DropColumn(
                name: "repair_request_line_id",
                table: "device_damage_sessions");
        }
    }
}
