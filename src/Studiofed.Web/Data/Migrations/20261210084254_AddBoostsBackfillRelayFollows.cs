using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210084254_AddBoostsBackfillRelayFollows : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_AnnounceActivities_PostId",
            table: "AnnounceActivities");

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "OutboxFetchedUtc",
            table: "RemoteActors",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "OutboxUrl",
            table: "RemoteActors",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "FollowActivityId",
            table: "RelaySubscriptions",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "RemoteBoosts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RemotePostId = table.Column<Guid>(type: "uuid", nullable: false),
                BoosterId = table.Column<Guid>(type: "uuid", nullable: false),
                ActivityId = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                BoostedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RemoteBoosts", x => x.Id);
                table.ForeignKey(
                    name: "FK_RemoteBoosts_RemoteActors_BoosterId",
                    column: x => x.BoosterId,
                    principalTable: "RemoteActors",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_RemoteBoosts_RemotePosts_RemotePostId",
                    column: x => x.RemotePostId,
                    principalTable: "RemotePosts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_RelaySubscriptions_FollowActivityId",
            table: "RelaySubscriptions",
            column: "FollowActivityId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_AnnounceActivities_PostId_RemoteActorId",
            table: "AnnounceActivities",
            columns: new[] { "PostId", "RemoteActorId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_AnnounceActivities_RemoteActorId",
            table: "AnnounceActivities",
            column: "RemoteActorId");

        migrationBuilder.CreateIndex(
            name: "IX_RemoteBoosts_ActivityId",
            table: "RemoteBoosts",
            column: "ActivityId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RemoteBoosts_BoosterId_BoostedUtc",
            table: "RemoteBoosts",
            columns: new[] { "BoosterId", "BoostedUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_RemoteBoosts_RemotePostId_BoosterId",
            table: "RemoteBoosts",
            columns: new[] { "RemotePostId", "BoosterId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "RemoteBoosts");

        migrationBuilder.DropIndex(
            name: "IX_RelaySubscriptions_FollowActivityId",
            table: "RelaySubscriptions");

        migrationBuilder.DropIndex(
            name: "IX_AnnounceActivities_PostId_RemoteActorId",
            table: "AnnounceActivities");

        migrationBuilder.DropIndex(
            name: "IX_AnnounceActivities_RemoteActorId",
            table: "AnnounceActivities");

        migrationBuilder.DropColumn(
            name: "OutboxFetchedUtc",
            table: "RemoteActors");

        migrationBuilder.DropColumn(
            name: "OutboxUrl",
            table: "RemoteActors");

        migrationBuilder.DropColumn(
            name: "FollowActivityId",
            table: "RelaySubscriptions");

        migrationBuilder.CreateIndex(
            name: "IX_AnnounceActivities_PostId",
            table: "AnnounceActivities",
            column: "PostId");
    }
}
