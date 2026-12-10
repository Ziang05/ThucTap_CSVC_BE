using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CSVC.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ProcurementStockFulfillment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_procurement_document_links_kind_document_code",
                table: "procurement_document_links");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "stock_plan_confirmed_at",
                table: "procurement_requests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "source_request_line_id",
                table: "procurement_request_lines",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "stock_fulfillment_quantity",
                table: "procurement_request_lines",
                type: "numeric(18,3)",
                precision: 18,
                scale: 3,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<Guid>(
                name: "procurement_request_line_id",
                table: "material_document_lines",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "procurement_stock_reservations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_line_id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: true),
                    material_id = table.Column<Guid>(type: "uuid", nullable: true),
                    quantity = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                    consumed_quantity = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_procurement_stock_reservations", x => x.id);
                    table.CheckConstraint("ck_procurement_reservation_kind", "(device_id IS NOT NULL AND material_id IS NULL AND quantity = 1) OR (device_id IS NULL AND material_id IS NOT NULL)");
                    table.CheckConstraint("ck_procurement_reservation_quantity", "quantity > 0 AND consumed_quantity >= 0 AND consumed_quantity <= quantity");
                    table.ForeignKey(
                        name: "FK_procurement_stock_reservations_devices_device_id",
                        column: x => x.device_id,
                        principalTable: "devices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_procurement_stock_reservations_materials_material_id",
                        column: x => x.material_id,
                        principalTable: "materials",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_procurement_stock_reservations_procurement_request_lines_re~",
                        column: x => x.request_line_id,
                        principalTable: "procurement_request_lines",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_procurement_stock_reservations_procurement_requests_request~",
                        column: x => x.request_id,
                        principalTable: "procurement_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            // Preserve existing task ownership without guessing a stock fulfillment plan.
            migrationBuilder.Sql("""
                UPDATE procurement_request_lines AS task_line
                SET source_request_line_id = source_line.id
                FROM procurement_requests AS task, procurement_request_lines AS source_line
                WHERE task_line.request_id = task.id AND task.parent_request_id = source_line.request_id
                  AND task_line.source_line_code = source_line.source_line_code;

                -- ALTER TABLE holds an exclusive lock through this migration transaction.
                -- Only populate the new reference; restore immutability before commit.
                ALTER TABLE material_document_lines DISABLE TRIGGER immutable_posted_material_line;
                UPDATE material_document_lines AS line
                SET procurement_request_line_id = source_line.id
                FROM material_documents AS document, procurement_request_lines AS source_line
                WHERE line.document_id = document.id AND document.procurement_request_id = source_line.request_id
                  AND line.source_line_code = source_line.source_line_code;
                ALTER TABLE material_document_lines ENABLE TRIGGER immutable_posted_material_line;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_procurement_request_lines_source_request_line_id",
                table: "procurement_request_lines",
                column: "source_request_line_id",
                unique: true,
                filter: "source_request_line_id IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_procurement_stock_fulfillment",
                table: "procurement_request_lines",
                sql: "stock_fulfillment_quantity >= 0 AND stock_fulfillment_quantity <= quantity");

            migrationBuilder.CreateIndex(
                name: "IX_procurement_document_links_kind_document_code_request_id",
                table: "procurement_document_links",
                columns: new[] { "kind", "document_code", "request_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_material_document_lines_procurement_request_line_id",
                table: "material_document_lines",
                column: "procurement_request_line_id");

            migrationBuilder.CreateIndex(
                name: "IX_procurement_stock_reservations_device_id",
                table: "procurement_stock_reservations",
                column: "device_id",
                unique: true,
                filter: "device_id IS NOT NULL AND consumed_quantity = 0");

            migrationBuilder.CreateIndex(
                name: "IX_procurement_stock_reservations_material_id",
                table: "procurement_stock_reservations",
                column: "material_id");

            migrationBuilder.CreateIndex(
                name: "IX_procurement_stock_reservations_request_id",
                table: "procurement_stock_reservations",
                column: "request_id");

            migrationBuilder.CreateIndex(
                name: "IX_procurement_stock_reservations_request_line_id_material_id",
                table: "procurement_stock_reservations",
                columns: new[] { "request_line_id", "material_id" },
                unique: true,
                filter: "material_id IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_material_document_lines_procurement_request_lines_procureme~",
                table: "material_document_lines",
                column: "procurement_request_line_id",
                principalTable: "procurement_request_lines",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_procurement_request_lines_procurement_request_lines_source_~",
                table: "procurement_request_lines",
                column: "source_request_line_id",
                principalTable: "procurement_request_lines",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_material_document_lines_procurement_request_lines_procureme~",
                table: "material_document_lines");

            migrationBuilder.DropForeignKey(
                name: "FK_procurement_request_lines_procurement_request_lines_source_~",
                table: "procurement_request_lines");

            migrationBuilder.DropTable(
                name: "procurement_stock_reservations");

            migrationBuilder.DropIndex(
                name: "IX_procurement_request_lines_source_request_line_id",
                table: "procurement_request_lines");

            migrationBuilder.DropCheckConstraint(
                name: "ck_procurement_stock_fulfillment",
                table: "procurement_request_lines");

            migrationBuilder.DropIndex(
                name: "IX_procurement_document_links_kind_document_code_request_id",
                table: "procurement_document_links");

            migrationBuilder.DropIndex(
                name: "IX_material_document_lines_procurement_request_line_id",
                table: "material_document_lines");

            migrationBuilder.DropColumn(
                name: "stock_plan_confirmed_at",
                table: "procurement_requests");

            migrationBuilder.DropColumn(
                name: "source_request_line_id",
                table: "procurement_request_lines");

            migrationBuilder.DropColumn(
                name: "stock_fulfillment_quantity",
                table: "procurement_request_lines");

            migrationBuilder.DropColumn(
                name: "procurement_request_line_id",
                table: "material_document_lines");

            migrationBuilder.CreateIndex(
                name: "IX_procurement_document_links_kind_document_code",
                table: "procurement_document_links",
                columns: new[] { "kind", "document_code" },
                unique: true);
        }
    }
}
