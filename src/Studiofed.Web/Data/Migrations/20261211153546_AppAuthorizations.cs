using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261211153546_AppAuthorizations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "OAuthApps",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ClientId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ClientSecretHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Website = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                RedirectUris = table.Column<List<string>>(type: "text[]", nullable: false),
                Scopes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OAuthApps", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "AppTokens",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                LocalUserId = table.Column<Guid>(type: "uuid", nullable: false),
                AppId = table.Column<Guid>(type: "uuid", nullable: true),
                Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                Scopes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                AccessTokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                AccessExpiresUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                RefreshTokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                RefreshExpiresUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastUsedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                RevokedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AppTokens", x => x.Id);
                table.ForeignKey(
                    name: "FK_AppTokens_LocalUsers_LocalUserId",
                    column: x => x.LocalUserId,
                    principalTable: "LocalUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_AppTokens_OAuthApps_AppId",
                    column: x => x.AppId,
                    principalTable: "OAuthApps",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "OAuthCodes",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CodeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                AppId = table.Column<Guid>(type: "uuid", nullable: false),
                LocalUserId = table.Column<Guid>(type: "uuid", nullable: false),
                RedirectUri = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                Scopes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                CodeChallenge = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                ExpiresUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UsedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OAuthCodes", x => x.Id);
                table.ForeignKey(
                    name: "FK_OAuthCodes_LocalUsers_LocalUserId",
                    column: x => x.LocalUserId,
                    principalTable: "LocalUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_OAuthCodes_OAuthApps_AppId",
                    column: x => x.AppId,
                    principalTable: "OAuthApps",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AppTokens_AccessTokenHash",
            table: "AppTokens",
            column: "AccessTokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_AppTokens_AppId",
            table: "AppTokens",
            column: "AppId");

        migrationBuilder.CreateIndex(
            name: "IX_AppTokens_LocalUserId_AppId",
            table: "AppTokens",
            columns: new[] { "LocalUserId", "AppId" });

        migrationBuilder.CreateIndex(
            name: "IX_AppTokens_RefreshTokenHash",
            table: "AppTokens",
            column: "RefreshTokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_OAuthApps_ClientId",
            table: "OAuthApps",
            column: "ClientId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_OAuthCodes_AppId",
            table: "OAuthCodes",
            column: "AppId");

        migrationBuilder.CreateIndex(
            name: "IX_OAuthCodes_CodeHash",
            table: "OAuthCodes",
            column: "CodeHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_OAuthCodes_LocalUserId",
            table: "OAuthCodes",
            column: "LocalUserId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AppTokens");

        migrationBuilder.DropTable(
            name: "OAuthCodes");

        migrationBuilder.DropTable(
            name: "OAuthApps");
    }
}
