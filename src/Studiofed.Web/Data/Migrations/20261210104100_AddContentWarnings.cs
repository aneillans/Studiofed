using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210104100_AddContentWarnings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "ExpandContentWarnings",
            table: "LocalUsers",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "MarkSensitiveByDefault",
            table: "LocalUsers",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "ShowSensitiveMedia",
            table: "LocalUsers",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "ContentWarning",
            table: "ImagePosts",
            type: "character varying(500)",
            maxLength: 500,
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "Sensitive",
            table: "ImagePosts",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "ContentWarning",
            table: "Comments",
            type: "character varying(500)",
            maxLength: 500,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ExpandContentWarnings",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "MarkSensitiveByDefault",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "ShowSensitiveMedia",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "ContentWarning",
            table: "ImagePosts");

        migrationBuilder.DropColumn(
            name: "Sensitive",
            table: "ImagePosts");

        migrationBuilder.DropColumn(
            name: "ContentWarning",
            table: "Comments");
    }
}
