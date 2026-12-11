using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210075542_AddLikes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_LikeActivities_PostId",
            table: "LikeActivities");

        migrationBuilder.AlterColumn<string>(
            name: "RemoteActorId",
            table: "LikeActivities",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AddColumn<Guid>(
            name: "LocalUserId",
            table: "LikeActivities",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "RemotePostLikes",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RemotePostId = table.Column<Guid>(type: "uuid", nullable: false),
                LocalUserId = table.Column<Guid>(type: "uuid", nullable: false),
                ActivityId = table.Column<string>(type: "text", nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RemotePostLikes", x => x.Id);
                table.ForeignKey(
                    name: "FK_RemotePostLikes_LocalUsers_LocalUserId",
                    column: x => x.LocalUserId,
                    principalTable: "LocalUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_RemotePostLikes_RemotePosts_RemotePostId",
                    column: x => x.RemotePostId,
                    principalTable: "RemotePosts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_LikeActivities_LocalUserId",
            table: "LikeActivities",
            column: "LocalUserId");

        migrationBuilder.CreateIndex(
            name: "IX_LikeActivities_PostId_LocalUserId",
            table: "LikeActivities",
            columns: new[] { "PostId", "LocalUserId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_LikeActivities_PostId_RemoteActorId",
            table: "LikeActivities",
            columns: new[] { "PostId", "RemoteActorId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_LikeActivities_RemoteActorId",
            table: "LikeActivities",
            column: "RemoteActorId");

        migrationBuilder.CreateIndex(
            name: "IX_RemotePostLikes_LocalUserId",
            table: "RemotePostLikes",
            column: "LocalUserId");

        migrationBuilder.CreateIndex(
            name: "IX_RemotePostLikes_RemotePostId_LocalUserId",
            table: "RemotePostLikes",
            columns: new[] { "RemotePostId", "LocalUserId" },
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_LikeActivities_LocalUsers_LocalUserId",
            table: "LikeActivities",
            column: "LocalUserId",
            principalTable: "LocalUsers",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_LikeActivities_LocalUsers_LocalUserId",
            table: "LikeActivities");

        migrationBuilder.DropTable(
            name: "RemotePostLikes");

        migrationBuilder.DropIndex(
            name: "IX_LikeActivities_LocalUserId",
            table: "LikeActivities");

        migrationBuilder.DropIndex(
            name: "IX_LikeActivities_PostId_LocalUserId",
            table: "LikeActivities");

        migrationBuilder.DropIndex(
            name: "IX_LikeActivities_PostId_RemoteActorId",
            table: "LikeActivities");

        migrationBuilder.DropIndex(
            name: "IX_LikeActivities_RemoteActorId",
            table: "LikeActivities");

        migrationBuilder.DropColumn(
            name: "LocalUserId",
            table: "LikeActivities");

        migrationBuilder.AlterColumn<string>(
            name: "RemoteActorId",
            table: "LikeActivities",
            type: "text",
            nullable: false,
            defaultValue: "",
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_LikeActivities_PostId",
            table: "LikeActivities",
            column: "PostId");
    }
}
