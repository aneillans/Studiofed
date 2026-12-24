using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261224213038_ReportedItems : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<List<Guid>>(
            name: "TargetCommentIds",
            table: "ModerationReports",
            type: "uuid[]",
            nullable: false,
            defaultValueSql: "'{}'");

        migrationBuilder.AddColumn<List<Guid>>(
            name: "TargetPostIds",
            table: "ModerationReports",
            type: "uuid[]",
            nullable: false,
            defaultValueSql: "'{}'");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "TargetCommentIds",
            table: "ModerationReports");

        migrationBuilder.DropColumn(
            name: "TargetPostIds",
            table: "ModerationReports");
    }
}
