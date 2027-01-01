using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20270101203156_ReplacedActorIds : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ReplacedActorIds",
            columns: table => new
            {
                OldUri = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                NewUri = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                OldInbox = table.Column<string>(type: "text", nullable: true),
                OldSharedInbox = table.Column<string>(type: "text", nullable: true),
                Except = table.Column<List<string>>(type: "text[]", nullable: false),
                ReplacedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                DueUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ReplacedActorIds", x => x.OldUri);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ReplacedActorIds_DueUtc",
            table: "ReplacedActorIds",
            column: "DueUtc");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ReplacedActorIds");
    }
}
