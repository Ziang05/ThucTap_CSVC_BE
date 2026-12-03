using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CSVC.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ProcurementRequestTasks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_procurement_requests_source_external_code",
                table: "procurement_requests");

            migrationBuilder.AddColumn<Guid>(
                name: "parent_request_id",
                table: "procurement_requests",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "task_group_key",
                table: "procurement_requests",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_procurement_requests_parent_request_id_task_group_key",
                table: "procurement_requests",
                columns: new[] { "parent_request_id", "task_group_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_procurement_requests_source_external_code",
                table: "procurement_requests",
                columns: new[] { "source", "external_code" },
                unique: true,
                filter: "parent_request_id IS NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_procurement_requests_procurement_requests_parent_request_id",
                table: "procurement_requests",
                column: "parent_request_id",
                principalTable: "procurement_requests",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM procurement_requests WHERE parent_request_id IS NOT NULL) THEN
                        RAISE EXCEPTION 'Cannot remove task scope and history. Restore a pre-upgrade backup instead.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropForeignKey(
                name: "FK_procurement_requests_procurement_requests_parent_request_id",
                table: "procurement_requests");

            migrationBuilder.DropIndex(
                name: "IX_procurement_requests_parent_request_id_task_group_key",
                table: "procurement_requests");

            migrationBuilder.DropIndex(
                name: "IX_procurement_requests_source_external_code",
                table: "procurement_requests");

            migrationBuilder.DropColumn(
                name: "parent_request_id",
                table: "procurement_requests");

            migrationBuilder.DropColumn(
                name: "task_group_key",
                table: "procurement_requests");

            migrationBuilder.CreateIndex(
                name: "IX_procurement_requests_source_external_code",
                table: "procurement_requests",
                columns: new[] { "source", "external_code" },
                unique: true);
        }
    }
}
