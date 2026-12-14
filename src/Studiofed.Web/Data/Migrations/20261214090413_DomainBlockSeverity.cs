using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261214090413_DomainBlockSeverity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameColumn(
            name: "Mode",
            table: "BlockedDomains",
            newName: "Severity");

        migrationBuilder.AddColumn<string>(
            name: "BaseUrl",
            table: "BlockedDomains",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "Obfuscate",
            table: "BlockedDomains",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "PublicComment",
            table: "BlockedDomains",
            type: "text",
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "PurgedUtc",
            table: "BlockedDomains",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "RejectMedia",
            table: "BlockedDomains",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "RejectReports",
            table: "BlockedDomains",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        // The old modes (BlockAll = 0, SilentDrop = 1) both refused everything, so both become Suspend (0). They're
        // marked purged: what was kept from them before suspensions removed anything stays, and only blocks made from
        // now on are purged.
        migrationBuilder.Sql("""UPDATE "BlockedDomains" SET "Severity" = 0, "PurgedUtc" = now();""");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "BaseUrl",
            table: "BlockedDomains");

        migrationBuilder.DropColumn(
            name: "Obfuscate",
            table: "BlockedDomains");

        migrationBuilder.DropColumn(
            name: "PublicComment",
            table: "BlockedDomains");

        migrationBuilder.DropColumn(
            name: "PurgedUtc",
            table: "BlockedDomains");

        migrationBuilder.DropColumn(
            name: "RejectMedia",
            table: "BlockedDomains");

        migrationBuilder.DropColumn(
            name: "RejectReports",
            table: "BlockedDomains");

        migrationBuilder.RenameColumn(
            name: "Severity",
            table: "BlockedDomains",
            newName: "Mode");
    }
}
