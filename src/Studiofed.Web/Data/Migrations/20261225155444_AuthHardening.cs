using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261225155444_AuthHardening : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "Confidential",
            table: "OAuthApps",
            type: "boolean",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "BoundTo",
            table: "AuthChallenges",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "GrantId",
            table: "AppTokens",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "IssuedUtc",
            table: "AppTokens",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ReplacedUtc",
            table: "AppTokens",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "ReplacesId",
            table: "AppTokens",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "RenewedFromId",
            table: "AppTokens",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "SecretRequired",
            table: "AppTokens",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        // Set-ups in progress have no start, so they have to be started again, with the password.
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "TotpStartedUtc",
            table: "LocalUsers",
            type: "timestamp with time zone",
            nullable: true);

        // Each token an app already holds came from an approval of its own.
        migrationBuilder.Sql("""UPDATE "AppTokens" SET "GrantId" = "Id" WHERE "AppId" IS NOT NULL;""");

        migrationBuilder.CreateIndex(
            name: "IX_AppTokens_GrantId",
            table: "AppTokens",
            column: "GrantId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_AppTokens_GrantId",
            table: "AppTokens");

        migrationBuilder.DropColumn(
            name: "Confidential",
            table: "OAuthApps");

        migrationBuilder.DropColumn(
            name: "TotpStartedUtc",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "BoundTo",
            table: "AuthChallenges");

        migrationBuilder.DropColumn(
            name: "GrantId",
            table: "AppTokens");

        migrationBuilder.DropColumn(
            name: "IssuedUtc",
            table: "AppTokens");

        migrationBuilder.DropColumn(
            name: "ReplacedUtc",
            table: "AppTokens");

        migrationBuilder.DropColumn(
            name: "ReplacesId",
            table: "AppTokens");

        migrationBuilder.DropColumn(
            name: "RenewedFromId",
            table: "AppTokens");

        migrationBuilder.DropColumn(
            name: "SecretRequired",
            table: "AppTokens");
    }
}
