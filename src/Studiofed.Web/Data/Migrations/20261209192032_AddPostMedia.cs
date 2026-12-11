using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261209192032_AddPostMedia : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "PostMedia",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PostId = table.Column<Guid>(type: "uuid", nullable: false),
                Position = table.Column<int>(type: "integer", nullable: false),
                ObjectKey = table.Column<string>(type: "text", nullable: false),
                ContentType = table.Column<string>(type: "text", nullable: false),
                Width = table.Column<int>(type: "integer", nullable: true),
                Height = table.Column<int>(type: "integer", nullable: true),
                BlurHash = table.Column<string>(type: "text", nullable: true),
                AltText = table.Column<string>(type: "text", nullable: true),
                Exif = table.Column<string>(type: "jsonb", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PostMedia", x => x.Id);
                table.ForeignKey(
                    name: "FK_PostMedia_ImagePosts_PostId",
                    column: x => x.PostId,
                    principalTable: "ImagePosts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_PostMedia_PostId_Position",
            table: "PostMedia",
            columns: new[] { "PostId", "Position" });

        // Every existing post becomes a one-image post: its image moves to PostMedia at position 0.
        migrationBuilder.Sql("""
            INSERT INTO "PostMedia" ("Id", "PostId", "Position", "ObjectKey", "ContentType", "Width", "Height", "BlurHash", "AltText", "Exif")
            SELECT gen_random_uuid(), "Id", 0, "MediaObjectKey", "ContentType", "Width", "Height", "BlurHash", "AltText", "Exif"
            FROM "ImagePosts";
            """);

        migrationBuilder.DropColumn(
            name: "AltText",
            table: "ImagePosts");

        migrationBuilder.DropColumn(
            name: "BlurHash",
            table: "ImagePosts");

        migrationBuilder.DropColumn(
            name: "ContentType",
            table: "ImagePosts");

        migrationBuilder.DropColumn(
            name: "Exif",
            table: "ImagePosts");

        migrationBuilder.DropColumn(
            name: "Height",
            table: "ImagePosts");

        migrationBuilder.DropColumn(
            name: "MediaObjectKey",
            table: "ImagePosts");

        migrationBuilder.DropColumn(
            name: "Width",
            table: "ImagePosts");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "AltText",
            table: "ImagePosts",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "BlurHash",
            table: "ImagePosts",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ContentType",
            table: "ImagePosts",
            type: "text",
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<string>(
            name: "Exif",
            table: "ImagePosts",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "Height",
            table: "ImagePosts",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "MediaObjectKey",
            table: "ImagePosts",
            type: "text",
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<int>(
            name: "Width",
            table: "ImagePosts",
            type: "integer",
            nullable: true);

        // Going back, each post keeps only its first image.
        migrationBuilder.Sql("""
            UPDATE "ImagePosts" p
            SET "MediaObjectKey" = m."ObjectKey", "ContentType" = m."ContentType", "Width" = m."Width",
                "Height" = m."Height", "BlurHash" = m."BlurHash", "AltText" = m."AltText", "Exif" = m."Exif"
            FROM "PostMedia" m
            WHERE m."PostId" = p."Id" AND m."Position" = 0;
            """);

        migrationBuilder.DropTable(
            name: "PostMedia");
    }
}
