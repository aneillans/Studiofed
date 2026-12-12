using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261212152702_TwoFactor : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "TotpEnabledUtc",
            table: "LocalUsers",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "TotpLastStep",
            table: "LocalUsers",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "TotpSecret",
            table: "LocalUsers",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "TwoFactorEnabled",
            table: "LocalUsers",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "AuthChallenges",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TokenHash = table.Column<string>(type: "text", nullable: false),
                Kind = table.Column<int>(type: "integer", nullable: false),
                LocalUserId = table.Column<Guid>(type: "uuid", nullable: true),
                OptionsJson = table.Column<string>(type: "text", nullable: true),
                FailedAttempts = table.Column<int>(type: "integer", nullable: false),
                ExpiresUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AuthChallenges", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Passkeys",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                LocalUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CredentialId = table.Column<byte[]>(type: "bytea", nullable: false),
                PublicKey = table.Column<byte[]>(type: "bytea", nullable: false),
                SignCount = table.Column<long>(type: "bigint", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastUsedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Passkeys", x => x.Id);
                table.ForeignKey(
                    name: "FK_Passkeys_LocalUsers_LocalUserId",
                    column: x => x.LocalUserId,
                    principalTable: "LocalUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "RecoveryCodes",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                LocalUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CodeHash = table.Column<string>(type: "text", nullable: false),
                UsedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RecoveryCodes", x => x.Id);
                table.ForeignKey(
                    name: "FK_RecoveryCodes_LocalUsers_LocalUserId",
                    column: x => x.LocalUserId,
                    principalTable: "LocalUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AuthChallenges_ExpiresUtc",
            table: "AuthChallenges",
            column: "ExpiresUtc");

        migrationBuilder.CreateIndex(
            name: "IX_AuthChallenges_TokenHash",
            table: "AuthChallenges",
            column: "TokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Passkeys_CredentialId",
            table: "Passkeys",
            column: "CredentialId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Passkeys_LocalUserId",
            table: "Passkeys",
            column: "LocalUserId");

        migrationBuilder.CreateIndex(
            name: "IX_RecoveryCodes_LocalUserId",
            table: "RecoveryCodes",
            column: "LocalUserId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AuthChallenges");

        migrationBuilder.DropTable(
            name: "Passkeys");

        migrationBuilder.DropTable(
            name: "RecoveryCodes");

        migrationBuilder.DropColumn(
            name: "TotpEnabledUtc",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "TotpLastStep",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "TotpSecret",
            table: "LocalUsers");

        migrationBuilder.DropColumn(
            name: "TwoFactorEnabled",
            table: "LocalUsers");
    }
}
