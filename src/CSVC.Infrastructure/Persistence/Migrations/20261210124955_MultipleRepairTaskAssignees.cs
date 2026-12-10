using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CSVC.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MultipleRepairTaskAssignees : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "damage_session_repair_assignees",
                columns: table => new
                {
                    damage_session_id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_damage_session_repair_assignees", x => new { x.damage_session_id, x.account_id });
                    table.ForeignKey(
                        name: "FK_damage_session_repair_assignees_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_damage_session_repair_assignees_device_damage_sessions_dama~",
                        column: x => x.damage_session_id,
                        principalTable: "device_damage_sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_damage_session_repair_assignees_account_id",
                table: "damage_session_repair_assignees",
                column: "account_id");

            migrationBuilder.Sql("""
                INSERT INTO damage_session_repair_assignees (damage_session_id, account_id)
                SELECT id, repair_assignee_account_id
                FROM device_damage_sessions
                WHERE repair_assignee_account_id IS NOT NULL
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "damage_session_repair_assignees");
        }
    }
}
