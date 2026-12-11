using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210115246_AddWatermarkPlacementAndDeliveryClaims : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "RenditionSweepDomain",
            table: "LocalUsers",
            type: "character varying(253)",
            maxLength: 253,
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "RenditionSweepRequestedUtc",
            table: "LocalUsers",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "WatermarkPosition",
            table: "LocalUsers",
            type: "character varying(16)",
            maxLength: 16,
            nullable: false,
            defaultValue: "BottomRight");

        migrationBuilder.AddColumn<string>(
            name: "WatermarkSize",
            table: "LocalUsers",
            type: "character varying(16)",
            maxLength: 16,
            nullable: false,
            defaultValue: "Medium");

        migrationBuilder.AddColumn<string>(
            name: "WatermarkStyle",
            table: "LocalUsers",
            type: "character varying(16)",
            maxLength: 16,
            nullable: false,
            defaultValue: "Strip");

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ClaimedUntilUtc",
            table: "FederatedActivities",
            type: "timestamp with time zone",
            nullable: true);

        // Sweep every account once, so renditions left over from before (unmarked copies of now-watermarked posts,
        // copies made for an older licence) are deleted.
        migrationBuilder.Sql("UPDATE \"LocalUsers\" SET \"RenditionSweepRequestedUtc\" = now();");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "RenditionSweepDomain",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "RenditionSweepRequestedUtc",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "WatermarkPosition",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "WatermarkSize",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "WatermarkStyle",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "ClaimedUntilUtc",
            table: "FederatedActivities");
    }
}
