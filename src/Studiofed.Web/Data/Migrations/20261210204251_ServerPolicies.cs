using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210204251_ServerPolicies : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "PoliciesAcceptedUtc",
            table: "SignUps",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "PoliciesAcceptedUtc",
            table: "LocalUsers",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "PolicyPages",
            columns: table => new
            {
                Slug = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Markdown = table.Column<string>(type: "character varying(100000)", maxLength: 100000, nullable: false),
                UpdatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                EffectiveDate = table.Column<DateOnly>(type: "date", nullable: true),
                Changelog = table.Column<string>(type: "character varying(5000)", maxLength: 5000, nullable: true),
                NotifiedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PolicyPages", x => x.Slug);
            });

        migrationBuilder.CreateTable(
            name: "ServerRules",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Text = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                Hint = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                Position = table.Column<int>(type: "integer", nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ServerRules", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ServerRules_Position",
            table: "ServerRules",
            column: "Position");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "PolicyPages");

        migrationBuilder.DropTable(
            name: "ServerRules");

        migrationBuilder.DropColumn(
            name: "PoliciesAcceptedUtc",
            table: "SignUps");

        migrationBuilder.DropColumn(
            name: "PoliciesAcceptedUtc",
            table: "LocalUsers");
    }
}
