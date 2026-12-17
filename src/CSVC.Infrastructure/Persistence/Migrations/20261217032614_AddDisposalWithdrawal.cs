using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CSVC.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDisposalWithdrawal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_device_disposal_events_action",
                table: "device_disposal_events");

            migrationBuilder.AddCheckConstraint(
                name: "ck_device_disposal_events_action",
                table: "device_disposal_events",
                sql: "action IN ('Created', 'DraftSaved', 'Submitted', 'Returned', 'Rejected', 'Approved', 'Cancelled', 'ResultsRecorded', 'Withdrawn')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_device_disposal_events_action",
                table: "device_disposal_events");

            migrationBuilder.AddCheckConstraint(
                name: "ck_device_disposal_events_action",
                table: "device_disposal_events",
                sql: "action IN ('Created', 'DraftSaved', 'Submitted', 'Returned', 'Rejected', 'Approved', 'Cancelled', 'ResultsRecorded')");
        }
    }
}
