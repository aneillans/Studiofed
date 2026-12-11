using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210092632_AddPixelfedImport : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "LegacyUri",
            table: "ImagePosts",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "LegacyRedirects",
            columns: table => new
            {
                Path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                Location = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_LegacyRedirects", x => x.Path);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ImagePosts_LegacyUri",
            table: "ImagePosts",
            column: "LegacyUri",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "LegacyRedirects");

        migrationBuilder.DropIndex(
            name: "IX_ImagePosts_LegacyUri",
            table: "ImagePosts");

        migrationBuilder.DropColumn(
            name: "LegacyUri",
            table: "ImagePosts");
    }
}
