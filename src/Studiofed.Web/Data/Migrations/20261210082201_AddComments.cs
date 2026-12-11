using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210082201_AddComments : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Comments",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PostId = table.Column<Guid>(type: "uuid", nullable: true),
                RemotePostId = table.Column<Guid>(type: "uuid", nullable: true),
                LocalUserId = table.Column<Guid>(type: "uuid", nullable: true),
                RemoteActorId = table.Column<string>(type: "text", nullable: true),
                Uri = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                Url = table.Column<string>(type: "text", nullable: true),
                Content = table.Column<string>(type: "character varying(5000)", maxLength: 5000, nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Comments", x => x.Id);
                table.ForeignKey(
                    name: "FK_Comments_ImagePosts_PostId",
                    column: x => x.PostId,
                    principalTable: "ImagePosts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Comments_LocalUsers_LocalUserId",
                    column: x => x.LocalUserId,
                    principalTable: "LocalUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Comments_RemotePosts_RemotePostId",
                    column: x => x.RemotePostId,
                    principalTable: "RemotePosts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Comments_LocalUserId",
            table: "Comments",
            column: "LocalUserId");

        migrationBuilder.CreateIndex(
            name: "IX_Comments_PostId_CreatedUtc",
            table: "Comments",
            columns: new[] { "PostId", "CreatedUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_Comments_RemoteActorId",
            table: "Comments",
            column: "RemoteActorId");

        migrationBuilder.CreateIndex(
            name: "IX_Comments_RemotePostId_CreatedUtc",
            table: "Comments",
            columns: new[] { "RemotePostId", "CreatedUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_Comments_Uri",
            table: "Comments",
            column: "Uri",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Comments");
    }
}
