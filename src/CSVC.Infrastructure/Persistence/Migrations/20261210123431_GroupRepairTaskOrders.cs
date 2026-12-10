using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CSVC.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GroupRepairTaskOrders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_repair_request_attempts_OrderId",
                table: "repair_request_attempts");

            migrationBuilder.CreateIndex(
                name: "IX_repair_request_attempts_OrderId_DamageSessionId",
                table: "repair_request_attempts",
                columns: new[] { "OrderId", "DamageSessionId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_repair_request_attempts_OrderId_DamageSessionId",
                table: "repair_request_attempts");

            migrationBuilder.CreateIndex(
                name: "IX_repair_request_attempts_OrderId",
                table: "repair_request_attempts",
                column: "OrderId",
                unique: true);
        }
    }
}
