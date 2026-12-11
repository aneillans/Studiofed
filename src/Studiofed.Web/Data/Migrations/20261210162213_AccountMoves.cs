using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210162213_AccountMoves : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<List<string>>(
            name: "AlsoKnownAs",
            table: "RemoteActors",
            type: "text[]",
            nullable: false,
            defaultValueSql: "'{}'::text[]");

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "MoveHandledUtc",
            table: "RemoteActors",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "MovedToUri",
            table: "RemoteActors",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true);

        migrationBuilder.AddColumn<List<string>>(
            name: "AlsoKnownAs",
            table: "LocalUsers",
            type: "text[]",
            nullable: false,
            defaultValueSql: "'{}'::text[]");

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "LastMoveUtc",
            table: "LocalUsers",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "MovedToUri",
            table: "LocalUsers",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AlsoKnownAs",
            table: "RemoteActors");

        migrationBuilder.DropColumn(
            name: "MoveHandledUtc",
            table: "RemoteActors");

        migrationBuilder.DropColumn(
            name: "MovedToUri",
            table: "RemoteActors");

        migrationBuilder.DropColumn(
            name: "AlsoKnownAs",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "LastMoveUtc",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "MovedToUri",
            table: "LocalUsers");
    }
}
