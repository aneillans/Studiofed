using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210154905_AccountLifecycle : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "DeletedUtc",
            table: "LocalUsers",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "LifecycleBaseUrl",
            table: "LocalUsers",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "PurgedUtc",
            table: "LocalUsers",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "SuspendedUtc",
            table: "LocalUsers",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_LocalUsers_DeletedUtc",
            table: "LocalUsers",
            column: "DeletedUtc");

        migrationBuilder.CreateIndex(
            name: "IX_LocalUsers_SuspendedUtc",
            table: "LocalUsers",
            column: "SuspendedUtc");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_LocalUsers_DeletedUtc",
            table: "LocalUsers");

        migrationBuilder.DropIndex(
            name: "IX_LocalUsers_SuspendedUtc",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "DeletedUtc",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "LifecycleBaseUrl",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "PurgedUtc",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "SuspendedUtc",
            table: "LocalUsers");
    }
}
