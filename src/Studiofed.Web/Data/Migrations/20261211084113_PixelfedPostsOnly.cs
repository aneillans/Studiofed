using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261211084113_PixelfedPostsOnly : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ImportedFrom",
            table: "ImagePosts",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ImportedFrom",
            table: "Albums",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_ImagePosts_ImportedFrom",
            table: "ImagePosts",
            column: "ImportedFrom",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Albums_ImportedFrom",
            table: "Albums",
            column: "ImportedFrom",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_ImagePosts_ImportedFrom",
            table: "ImagePosts");

        migrationBuilder.DropIndex(
            name: "IX_Albums_ImportedFrom",
            table: "Albums");

        migrationBuilder.DropColumn(
            name: "ImportedFrom",
            table: "ImagePosts");

        migrationBuilder.DropColumn(
            name: "ImportedFrom",
            table: "Albums");
    }
}
