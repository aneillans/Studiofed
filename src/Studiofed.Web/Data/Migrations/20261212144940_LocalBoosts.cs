using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261212144940_LocalBoosts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "RemoteActorId",
            table: "AnnounceActivities",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AddColumn<Guid>(
            name: "LocalUserId",
            table: "AnnounceActivities",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "RemotePostBoosts",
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
                table.PrimaryKey("PK_RemotePostBoosts", x => x.Id);
                table.ForeignKey(
                    name: "FK_RemotePostBoosts_LocalUsers_LocalUserId",
                    column: x => x.LocalUserId,
                    principalTable: "LocalUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_RemotePostBoosts_RemotePosts_RemotePostId",
                    column: x => x.RemotePostId,
                    principalTable: "RemotePosts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AnnounceActivities_LocalUserId_CreatedUtc",
            table: "AnnounceActivities",
            columns: new[] { "LocalUserId", "CreatedUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_AnnounceActivities_PostId_LocalUserId",
            table: "AnnounceActivities",
            columns: new[] { "PostId", "LocalUserId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RemotePostBoosts_ActivityId",
            table: "RemotePostBoosts",
            column: "ActivityId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RemotePostBoosts_LocalUserId_CreatedUtc",
            table: "RemotePostBoosts",
            columns: new[] { "LocalUserId", "CreatedUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_RemotePostBoosts_RemotePostId_LocalUserId",
            table: "RemotePostBoosts",
            columns: new[] { "RemotePostId", "LocalUserId" },
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_AnnounceActivities_LocalUsers_LocalUserId",
            table: "AnnounceActivities",
            column: "LocalUserId",
            principalTable: "LocalUsers",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_AnnounceActivities_LocalUsers_LocalUserId",
            table: "AnnounceActivities");

        migrationBuilder.DropTable(
            name: "RemotePostBoosts");

        migrationBuilder.DropIndex(
            name: "IX_AnnounceActivities_LocalUserId_CreatedUtc",
            table: "AnnounceActivities");

        migrationBuilder.DropIndex(
            name: "IX_AnnounceActivities_PostId_LocalUserId",
            table: "AnnounceActivities");

        migrationBuilder.DropColumn(
            name: "LocalUserId",
            table: "AnnounceActivities");

        migrationBuilder.AlterColumn<string>(
            name: "RemoteActorId",
            table: "AnnounceActivities",
            type: "text",
            nullable: false,
            defaultValue: "",
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);
    }
}
