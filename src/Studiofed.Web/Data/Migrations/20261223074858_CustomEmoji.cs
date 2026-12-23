using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261223074858_CustomEmoji : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "CustomEmojis",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Shortcode = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                Domain = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                ImageKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                ContentType = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                StaticKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                Disabled = table.Column<bool>(type: "boolean", nullable: false),
                VisibleInPicker = table.Column<bool>(type: "boolean", nullable: false),
                Category = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                RemoteImageUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                FetchDueUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                FetchAttempts = table.Column<int>(type: "integer", nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CustomEmojis", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_CustomEmojis_Domain_Shortcode",
            table: "CustomEmojis",
            columns: new[] { "Domain", "Shortcode" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CustomEmojis_FetchDueUtc",
            table: "CustomEmojis",
            column: "FetchDueUtc",
            filter: "\"FetchDueUtc\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "CustomEmojis");
    }
}
