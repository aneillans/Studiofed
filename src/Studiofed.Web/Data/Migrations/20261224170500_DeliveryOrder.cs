using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261224170500_DeliveryOrder : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ObjectKey",
            table: "FederatedActivities",
            type: "character varying(512)",
            maxLength: 512,
            nullable: true);

        // On a digest of the inbox, as an address from another server can be too long to index.
        migrationBuilder.Sql("""CREATE INDEX "IX_FederatedActivities_ObjectKey_Inbox" ON "FederatedActivities" ("ObjectKey", md5("DestinationInbox")) WHERE "ObjectKey" IS NOT NULL;""");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DROP INDEX "IX_FederatedActivities_ObjectKey_Inbox";""");
        migrationBuilder.DropColumn(
            name: "ObjectKey",
            table: "FederatedActivities");
    }
}
