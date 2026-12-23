using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261223205200_CommentVisibility : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<List<Guid>>(
            name: "AddressedUserIds",
            table: "Comments",
            type: "uuid[]",
            nullable: false,
            defaultValueSql: "'{}'");

        migrationBuilder.AddColumn<string>(
            name: "Visibility",
            table: "Comments",
            type: "character varying(20)",
            maxLength: 20,
            nullable: false,
            // Comments so far were as visible as their post, which is still checked on every read.
            defaultValue: "Public");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AddressedUserIds",
            table: "Comments");

        migrationBuilder.DropColumn(
            name: "Visibility",
            table: "Comments");
    }
}
