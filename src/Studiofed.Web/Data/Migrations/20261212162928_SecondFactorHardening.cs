using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261212162928_SecondFactorHardening : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "CreatedUtc",
            table: "AuthChallenges",
            type: "timestamp with time zone",
            nullable: false,
            defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

        migrationBuilder.CreateIndex(
            name: "IX_AuthChallenges_LocalUserId_CreatedUtc",
            table: "AuthChallenges",
            columns: new[] { "LocalUserId", "CreatedUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_AuthChallenges_LocalUserId_CreatedUtc",
            table: "AuthChallenges");

        migrationBuilder.DropColumn(
            name: "CreatedUtc",
            table: "AuthChallenges");
    }
}
