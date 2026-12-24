using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261224193846_EmailChange : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "EmailChangeExpiresUtc",
            table: "LocalUsers",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EmailChangeTokenHash",
            table: "LocalUsers",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PendingEmail",
            table: "LocalUsers",
            type: "character varying(320)",
            maxLength: 320,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_LocalUsers_EmailChangeTokenHash",
            table: "LocalUsers",
            column: "EmailChangeTokenHash");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_LocalUsers_EmailChangeTokenHash",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "EmailChangeExpiresUtc",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "EmailChangeTokenHash",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "PendingEmail",
            table: "LocalUsers");
    }
}
