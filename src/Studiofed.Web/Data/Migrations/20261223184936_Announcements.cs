using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261223184936_Announcements : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Announcements",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Markdown = table.Column<string>(type: "character varying(5000)", maxLength: 5000, nullable: false),
                Audience = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                StartsUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                EndsUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                PublishedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Announcements", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "AnnouncementDismissals",
            columns: table => new
            {
                AnnouncementId = table.Column<Guid>(type: "uuid", nullable: false),
                LocalUserId = table.Column<Guid>(type: "uuid", nullable: false),
                DismissedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AnnouncementDismissals", x => new { x.AnnouncementId, x.LocalUserId });
                table.ForeignKey(
                    name: "FK_AnnouncementDismissals_Announcements_AnnouncementId",
                    column: x => x.AnnouncementId,
                    principalTable: "Announcements",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_AnnouncementDismissals_LocalUsers_LocalUserId",
                    column: x => x.LocalUserId,
                    principalTable: "LocalUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AnnouncementDismissals_LocalUserId",
            table: "AnnouncementDismissals",
            column: "LocalUserId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AnnouncementDismissals");

        migrationBuilder.DropTable(
            name: "Announcements");
    }
}
