using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CSVC.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDeviceDisposals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "disposed_at",
                table: "devices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "device_disposals",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    disposal_code = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    notes = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    created_by_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    submitted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    submission_no = table.Column<int>(type: "integer", nullable: false),
                    approved_by_account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    approved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decision_reference = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_device_disposals", x => x.id);
                    table.CheckConstraint("ck_device_disposals_approval", "(status IN ('Approved', 'PartiallyProcessed', 'Completed')\n    AND approved_by_account_id IS NOT NULL AND approved_at IS NOT NULL\n    AND approved_at BETWEEN submitted_at AND updated_at\n    AND decision_reference IS NOT NULL AND btrim(decision_reference) <> '')\nOR (status NOT IN ('Approved', 'PartiallyProcessed', 'Completed')\n    AND approved_by_account_id IS NULL AND approved_at IS NULL AND decision_reference IS NULL)");
                    table.CheckConstraint("ck_device_disposals_completion", "(status = 'Completed' AND completed_at IS NOT NULL AND completed_at BETWEEN approved_at AND updated_at)\nOR (status <> 'Completed' AND completed_at IS NULL)");
                    table.CheckConstraint("ck_device_disposals_progress", "version >= 1 AND submission_no >= 0 AND updated_at >= created_at\nAND ((submission_no = 0 AND submitted_at IS NULL AND status IN ('Draft', 'Cancelled'))\n  OR (submission_no > 0 AND submitted_at IS NOT NULL AND submitted_at BETWEEN created_at AND updated_at))");
                    table.CheckConstraint("ck_device_disposals_status", "status IN ('Draft', 'PendingApproval', 'Cancelled', 'Rejected', 'Approved', 'PartiallyProcessed', 'Completed')");
                    table.CheckConstraint("ck_device_disposals_text", "btrim(disposal_code) <> '' AND (reason IS NULL OR btrim(reason) <> '') AND (notes IS NULL OR btrim(notes) <> '') AND (status IN ('Draft', 'Cancelled') OR reason IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_device_disposals_accounts_approved_by_account_id",
                        column: x => x.approved_by_account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_device_disposals_accounts_created_by_account_id",
                        column: x => x.created_by_account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "device_disposal_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    disposal_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    action = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    actor_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    from_status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                    to_status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    version_after = table.Column<int>(type: "integer", nullable: false),
                    submission_no = table.Column<int>(type: "integer", nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    before_data = table.Column<string>(type: "jsonb", nullable: true),
                    after_data = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_device_disposal_events", x => x.id);
                    table.UniqueConstraint("AK_device_disposal_events_disposal_id_id", x => new { x.disposal_id, x.id });
                    table.CheckConstraint("ck_device_disposal_events_action", "action IN ('Created', 'DraftSaved', 'Submitted', 'Returned', 'Rejected', 'Approved', 'Cancelled', 'ResultsRecorded')");
                    table.CheckConstraint("ck_device_disposal_events_payload", "version_after >= 1 AND submission_no >= 0\nAND (reason IS NULL OR btrim(reason) <> '')\nAND (action NOT IN ('Returned', 'Rejected') OR reason IS NOT NULL)\nAND jsonb_typeof(after_data) = 'object'\nAND ((action = 'Created' AND before_data IS NULL AND from_status IS NULL AND version_after = 1\n  AND submission_no = 0 AND to_status = 'Draft')\n  OR (action <> 'Created' AND before_data IS NOT NULL AND jsonb_typeof(before_data) = 'object'\n    AND from_status IS NOT NULL AND version_after > 1))");
                    table.CheckConstraint("ck_device_disposal_events_request", "request_id <> '00000000-0000-0000-0000-000000000000' AND request_hash ~ '^[0-9a-fA-F]{64}$'");
                    table.CheckConstraint("ck_device_disposal_events_status", "(from_status IS NULL OR from_status IN ('Draft', 'PendingApproval', 'Cancelled', 'Rejected', 'Approved', 'PartiallyProcessed', 'Completed')) AND to_status IN ('Draft', 'PendingApproval', 'Cancelled', 'Rejected', 'Approved', 'PartiallyProcessed', 'Completed')");
                    table.ForeignKey(
                        name: "FK_device_disposal_events_accounts_actor_account_id",
                        column: x => x.actor_account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_device_disposal_events_device_disposals_disposal_id",
                        column: x => x.disposal_id,
                        principalTable: "device_disposals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "device_disposal_items",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    disposal_id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    line_no = table.Column<int>(type: "integer", nullable: false),
                    device_code_snapshot = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    device_name_snapshot = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    department_id_snapshot = table.Column<Guid>(type: "uuid", nullable: false),
                    department_code_snapshot = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    area_id_snapshot = table.Column<Guid>(type: "uuid", nullable: true),
                    area_code_snapshot = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    condition_snapshot = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    result_status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    result_event_id = table.Column<Guid>(type: "uuid", nullable: true),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    recorded_by_account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    performed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    evidence_reference = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    result_reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    result_notes = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    closed_damage_session_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_device_disposal_items", x => x.id);
                    table.CheckConstraint("ck_device_disposal_items_line", "line_no BETWEEN 1 AND 200");
                    table.CheckConstraint("ck_device_disposal_items_result", "(result_notes IS NULL OR btrim(result_notes) <> '') AND (\n  (result_status = 'Pending' AND result_event_id IS NULL AND recorded_at IS NULL\n    AND recorded_by_account_id IS NULL AND performed_at IS NULL AND evidence_reference IS NULL\n    AND result_reason IS NULL AND result_notes IS NULL AND closed_damage_session_id IS NULL)\n  OR (result_event_id IS NOT NULL AND recorded_at IS NOT NULL AND recorded_by_account_id IS NOT NULL AND (\n    (result_status = 'Disposed' AND performed_at IS NOT NULL AND performed_at <= recorded_at\n      AND evidence_reference IS NOT NULL AND btrim(evidence_reference) <> '' AND result_reason IS NULL)\n    OR (result_status = 'NotPerformed' AND performed_at IS NULL AND evidence_reference IS NULL\n      AND result_reason IS NOT NULL AND btrim(result_reason) <> '' AND closed_damage_session_id IS NULL)\n  ))\n)");
                    table.CheckConstraint("ck_device_disposal_items_snapshot", "btrim(device_code_snapshot) <> '' AND btrim(device_name_snapshot) <> ''\nAND btrim(department_code_snapshot) <> '' AND condition_snapshot IN ('Good', 'Damaged', 'Missing')\nAND ((area_id_snapshot IS NULL AND area_code_snapshot IS NULL)\n  OR (area_id_snapshot IS NOT NULL AND area_code_snapshot IS NOT NULL AND btrim(area_code_snapshot) <> ''))");
                    table.ForeignKey(
                        name: "FK_device_disposal_items_accounts_recorded_by_account_id",
                        column: x => x.recorded_by_account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_device_disposal_items_areas_area_id_snapshot",
                        column: x => x.area_id_snapshot,
                        principalTable: "areas",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_device_disposal_items_departments_department_id_snapshot",
                        column: x => x.department_id_snapshot,
                        principalTable: "departments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_device_disposal_items_device_damage_sessions_closed_damage_~",
                        column: x => x.closed_damage_session_id,
                        principalTable: "device_damage_sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_device_disposal_items_device_disposal_events_disposal_id_re~",
                        columns: x => new { x.disposal_id, x.result_event_id },
                        principalTable: "device_disposal_events",
                        principalColumns: new[] { "disposal_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_device_disposal_items_device_disposals_disposal_id",
                        column: x => x.disposal_id,
                        principalTable: "device_disposals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_device_disposal_items_devices_device_id",
                        column: x => x.device_id,
                        principalTable: "devices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_devices_disposed",
                table: "devices",
                sql: "disposed_at IS NULL OR (quantity = 0 AND use_state = 'Unspecified')");

            migrationBuilder.CreateIndex(
                name: "IX_device_disposal_events_actor_account_id",
                table: "device_disposal_events",
                column: "actor_account_id");

            migrationBuilder.CreateIndex(
                name: "IX_device_disposal_events_disposal_id_version_after",
                table: "device_disposal_events",
                columns: new[] { "disposal_id", "version_after" },
                unique: true,
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "uq_device_disposal_events_request_id",
                table: "device_disposal_events",
                column: "request_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_device_disposal_items_area_id_snapshot",
                table: "device_disposal_items",
                column: "area_id_snapshot");

            migrationBuilder.CreateIndex(
                name: "IX_device_disposal_items_closed_damage_session_id",
                table: "device_disposal_items",
                column: "closed_damage_session_id",
                unique: true,
                filter: "closed_damage_session_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_device_disposal_items_department_id_snapshot",
                table: "device_disposal_items",
                column: "department_id_snapshot");

            migrationBuilder.CreateIndex(
                name: "IX_device_disposal_items_device_id_disposal_id",
                table: "device_disposal_items",
                columns: new[] { "device_id", "disposal_id" });

            migrationBuilder.CreateIndex(
                name: "IX_device_disposal_items_disposal_id_device_id",
                table: "device_disposal_items",
                columns: new[] { "disposal_id", "device_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_device_disposal_items_disposal_id_line_no",
                table: "device_disposal_items",
                columns: new[] { "disposal_id", "line_no" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_device_disposal_items_disposal_id_result_event_id",
                table: "device_disposal_items",
                columns: new[] { "disposal_id", "result_event_id" });

            migrationBuilder.CreateIndex(
                name: "IX_device_disposal_items_recorded_by_account_id",
                table: "device_disposal_items",
                column: "recorded_by_account_id");

            migrationBuilder.CreateIndex(
                name: "uq_device_disposal_items_disposed_device",
                table: "device_disposal_items",
                column: "device_id",
                unique: true,
                filter: "result_status = 'Disposed'");

            migrationBuilder.CreateIndex(
                name: "IX_device_disposals_approved_by_account_id",
                table: "device_disposals",
                column: "approved_by_account_id");

            migrationBuilder.CreateIndex(
                name: "IX_device_disposals_created_by_account_id_created_at_id",
                table: "device_disposals",
                columns: new[] { "created_by_account_id", "created_at", "id" },
                descending: new[] { false, true, false });

            migrationBuilder.CreateIndex(
                name: "IX_device_disposals_status_created_at_id",
                table: "device_disposals",
                columns: new[] { "status", "created_at", "id" },
                descending: new[] { false, true, false });

            migrationBuilder.CreateIndex(
                name: "uq_device_disposals_code",
                table: "device_disposals",
                column: "disposal_code",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "device_disposal_items");

            migrationBuilder.DropTable(
                name: "device_disposal_events");

            migrationBuilder.DropTable(
                name: "device_disposals");

            migrationBuilder.DropCheckConstraint(
                name: "ck_devices_disposed",
                table: "devices");

            migrationBuilder.DropColumn(
                name: "disposed_at",
                table: "devices");
        }
    }
}
