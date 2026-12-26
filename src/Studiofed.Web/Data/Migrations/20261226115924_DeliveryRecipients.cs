using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261226115924_DeliveryRecipients : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "RecipientActorId",
            table: "FederatedActivities",
            type: "text",
            nullable: true);

        // Deliveries of posts from before they had a key start their own id with the post's. With it, a post that's
        // deleted or restricted later is taken back from the servers those went to.
        migrationBuilder.Sql("""
            UPDATE "FederatedActivities" a SET "ObjectKey" = p."Id"::text
            FROM "ImagePosts" p
            WHERE a."ObjectKey" IS NULL AND a."Direction" = 1 AND a."DestinationInbox" IS NOT NULL
              AND a."Type" IN ('Create', 'Update', 'Delete') AND split_part(a."ActivityId", ':', 1) = p."Id"::text;
            """);

        // Followers whose server has given them a new inbox since they followed. From now on it's changed along with the
        // actor's.
        migrationBuilder.Sql("""
            UPDATE "FollowRequests" f SET "RemoteInbox" = a."Inbox"
            FROM "RemoteActors" a
            WHERE a."Uri" = f."RemoteActorId" AND f."FollowerUserId" IS NULL
              AND f."RemoteInbox" <> '' AND a."Inbox" <> '' AND f."RemoteInbox" <> a."Inbox";
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "RecipientActorId",
            table: "FederatedActivities");
    }
}
