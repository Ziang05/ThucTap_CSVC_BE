using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CSVC.Infrastructure.Persistence.Migrations;

[DbContext(typeof(CsvcDbContext))]
[Migration("20261202175708_AllowServiceOrderRevision")]
public sealed class AllowServiceOrderRevision : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => ServiceOrderDrafts.SetSourceWriteGuard(migrationBuilder, allowDrafts: true, allowRevision: true);

    protected override void Down(MigrationBuilder migrationBuilder)
        => ServiceOrderDrafts.SetSourceWriteGuard(migrationBuilder, allowDrafts: true);
}
