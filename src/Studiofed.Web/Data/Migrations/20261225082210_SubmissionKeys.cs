using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261225082210_SubmissionKeys : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "PostedUtc",
            table: "PendingMedia",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "SubmissionKeys",
            columns: table => new
            {
                LocalUserId = table.Column<Guid>(type: "uuid", nullable: false),
                Key = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                ItemId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SubmissionKeys", x => new { x.LocalUserId, x.Key });
                table.ForeignKey(
                    name: "FK_SubmissionKeys_LocalUsers_LocalUserId",
                    column: x => x.LocalUserId,
                    principalTable: "LocalUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_SubmissionKeys_CreatedUtc",
            table: "SubmissionKeys",
            column: "CreatedUtc");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "SubmissionKeys");

        migrationBuilder.DropColumn(
            name: "PostedUtc",
            table: "PendingMedia");
    }
}
