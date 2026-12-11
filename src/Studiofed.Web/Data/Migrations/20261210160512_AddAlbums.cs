using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210160512_AddAlbums : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Albums",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Title = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                Tags = table.Column<List<string>>(type: "text[]", nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Albums", x => x.Id);
                table.ForeignKey(
                    name: "FK_Albums_LocalUsers_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "LocalUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "AlbumItems",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                AlbumId = table.Column<Guid>(type: "uuid", nullable: false),
                PostId = table.Column<Guid>(type: "uuid", nullable: false),
                Position = table.Column<int>(type: "integer", nullable: false),
                AddedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AlbumItems", x => x.Id);
                table.ForeignKey(
                    name: "FK_AlbumItems_Albums_AlbumId",
                    column: x => x.AlbumId,
                    principalTable: "Albums",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_AlbumItems_ImagePosts_PostId",
                    column: x => x.PostId,
                    principalTable: "ImagePosts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AlbumItems_AlbumId_Position",
            table: "AlbumItems",
            columns: new[] { "AlbumId", "Position" });

        migrationBuilder.CreateIndex(
            name: "IX_AlbumItems_AlbumId_PostId",
            table: "AlbumItems",
            columns: new[] { "AlbumId", "PostId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_AlbumItems_PostId",
            table: "AlbumItems",
            column: "PostId");

        migrationBuilder.CreateIndex(
            name: "IX_Albums_OwnerId_CreatedUtc",
            table: "Albums",
            columns: new[] { "OwnerId", "CreatedUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AlbumItems");

        migrationBuilder.DropTable(
            name: "Albums");
    }
}
