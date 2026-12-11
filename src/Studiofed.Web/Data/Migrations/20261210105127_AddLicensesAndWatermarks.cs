using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210105127_AddLicensesAndWatermarks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "License",
            table: "RemotePosts",
            type: "character varying(32)",
            maxLength: 32,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "DefaultLicense",
            table: "LocalUsers",
            type: "character varying(32)",
            maxLength: 32,
            nullable: false,
            defaultValue: "AllRightsReserved");

        migrationBuilder.AddColumn<bool>(
            name: "WatermarkHandle",
            table: "LocalUsers",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "WatermarkLicense",
            table: "LocalUsers",
            type: "boolean",
            nullable: false,
            defaultValue: true);

        migrationBuilder.AddColumn<string>(
            name: "License",
            table: "ImagePosts",
            type: "character varying(32)",
            maxLength: 32,
            nullable: false,
            defaultValue: "AllRightsReserved");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "License",
            table: "RemotePosts");

        migrationBuilder.DropColumn(
            name: "DefaultLicense",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "WatermarkHandle",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "WatermarkLicense",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "License",
            table: "ImagePosts");
    }
}
