using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261211100940_RelayedPostsAndSettings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "RelayedUtc",
            table: "RemotePosts",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "InstanceSettings",
            columns: table => new
            {
                Key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Value = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                UpdatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_InstanceSettings", x => x.Key);
            });

        migrationBuilder.CreateIndex(
            name: "IX_RemotePosts_RelayedUtc",
            table: "RemotePosts",
            column: "RelayedUtc");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "InstanceSettings");

        migrationBuilder.DropIndex(
            name: "IX_RemotePosts_RelayedUtc",
            table: "RemotePosts");

        migrationBuilder.DropColumn(
            name: "RelayedUtc",
            table: "RemotePosts");
    }
}
