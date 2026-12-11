using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261209184203_AddFollowing : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "FollowerUserId",
            table: "FollowRequests",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "RemoteActors",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Uri = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                Type = table.Column<string>(type: "text", nullable: false),
                Username = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Domain = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                DisplayName = table.Column<string>(type: "text", nullable: false),
                Summary = table.Column<string>(type: "text", nullable: false),
                AvatarUrl = table.Column<string>(type: "text", nullable: true),
                ProfileUrl = table.Column<string>(type: "text", nullable: true),
                Inbox = table.Column<string>(type: "text", nullable: false),
                SharedInbox = table.Column<string>(type: "text", nullable: true),
                FollowersUrl = table.Column<string>(type: "text", nullable: true),
                PublicKeyId = table.Column<string>(type: "text", nullable: true),
                PublicKeyPem = table.Column<string>(type: "text", nullable: true),
                ManuallyApprovesFollowers = table.Column<bool>(type: "boolean", nullable: false),
                FetchedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RemoteActors", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "RemoteFollows",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                LocalUserId = table.Column<Guid>(type: "uuid", nullable: false),
                RemoteActorId = table.Column<Guid>(type: "uuid", nullable: false),
                FollowActivityId = table.Column<string>(type: "text", nullable: false),
                State = table.Column<int>(type: "integer", nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                AcceptedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RemoteFollows", x => x.Id);
                table.ForeignKey(
                    name: "FK_RemoteFollows_LocalUsers_LocalUserId",
                    column: x => x.LocalUserId,
                    principalTable: "LocalUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_RemoteFollows_RemoteActors_RemoteActorId",
                    column: x => x.RemoteActorId,
                    principalTable: "RemoteActors",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_FollowRequests_FollowerUserId",
            table: "FollowRequests",
            column: "FollowerUserId");

        migrationBuilder.CreateIndex(
            name: "IX_RemoteActors_PublicKeyId",
            table: "RemoteActors",
            column: "PublicKeyId");

        migrationBuilder.CreateIndex(
            name: "IX_RemoteActors_Uri",
            table: "RemoteActors",
            column: "Uri",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RemoteActors_Username_Domain",
            table: "RemoteActors",
            columns: new[] { "Username", "Domain" });

        migrationBuilder.CreateIndex(
            name: "IX_RemoteFollows_FollowActivityId",
            table: "RemoteFollows",
            column: "FollowActivityId");

        migrationBuilder.CreateIndex(
            name: "IX_RemoteFollows_LocalUserId_RemoteActorId",
            table: "RemoteFollows",
            columns: new[] { "LocalUserId", "RemoteActorId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RemoteFollows_RemoteActorId",
            table: "RemoteFollows",
            column: "RemoteActorId");

        migrationBuilder.AddForeignKey(
            name: "FK_FollowRequests_LocalUsers_FollowerUserId",
            table: "FollowRequests",
            column: "FollowerUserId",
            principalTable: "LocalUsers",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_FollowRequests_LocalUsers_FollowerUserId",
            table: "FollowRequests");

        migrationBuilder.DropTable(
            name: "RemoteFollows");

        migrationBuilder.DropTable(
            name: "RemoteActors");

        migrationBuilder.DropIndex(
            name: "IX_FollowRequests_FollowerUserId",
            table: "FollowRequests");

        migrationBuilder.DropColumn(
            name: "FollowerUserId",
            table: "FollowRequests");
    }
}
