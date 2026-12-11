using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210121853_AddRegistrationAndInvites : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Invites",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Code = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                CreatedById = table.Column<Guid>(type: "uuid", nullable: false),
                Comment = table.Column<string>(type: "character varying(420)", maxLength: 420, nullable: true),
                MaxUses = table.Column<int>(type: "integer", nullable: true),
                Uses = table.Column<int>(type: "integer", nullable: false),
                ExpiresUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                AutoFollow = table.Column<bool>(type: "boolean", nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Invites", x => x.Id);
                table.ForeignKey(
                    name: "FK_Invites_LocalUsers_CreatedById",
                    column: x => x.CreatedById,
                    principalTable: "LocalUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "SignUps",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Username = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                NormalizedUsername = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                PasswordHash = table.Column<string>(type: "text", nullable: false),
                Reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                InviteId = table.Column<Guid>(type: "uuid", nullable: true),
                NeedsApproval = table.Column<bool>(type: "boolean", nullable: false),
                State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                EmailConfirmedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ConfirmationTokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                ConfirmationEmailsSent = table.Column<int>(type: "integer", nullable: false),
                ReplyTokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ReviewedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SignUps", x => x.Id);
                table.ForeignKey(
                    name: "FK_SignUps_Invites_InviteId",
                    column: x => x.InviteId,
                    principalTable: "Invites",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateTable(
            name: "SignUpMessages",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                SignUpId = table.Column<Guid>(type: "uuid", nullable: false),
                FromAdmin = table.Column<bool>(type: "boolean", nullable: false),
                AuthorUsername = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                Text = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SignUpMessages", x => x.Id);
                table.ForeignKey(
                    name: "FK_SignUpMessages_SignUps_SignUpId",
                    column: x => x.SignUpId,
                    principalTable: "SignUps",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Invites_Code",
            table: "Invites",
            column: "Code",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Invites_CreatedById",
            table: "Invites",
            column: "CreatedById");

        migrationBuilder.CreateIndex(
            name: "IX_SignUpMessages_SignUpId_CreatedUtc",
            table: "SignUpMessages",
            columns: new[] { "SignUpId", "CreatedUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_SignUps_ConfirmationTokenHash",
            table: "SignUps",
            column: "ConfirmationTokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_SignUps_CreatedUtc",
            table: "SignUps",
            column: "CreatedUtc");

        migrationBuilder.CreateIndex(
            name: "IX_SignUps_Email",
            table: "SignUps",
            column: "Email",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_SignUps_InviteId",
            table: "SignUps",
            column: "InviteId");

        migrationBuilder.CreateIndex(
            name: "IX_SignUps_NormalizedUsername",
            table: "SignUps",
            column: "NormalizedUsername",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_SignUps_ReplyTokenHash",
            table: "SignUps",
            column: "ReplyTokenHash",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "SignUpMessages");

        migrationBuilder.DropTable(
            name: "SignUps");

        migrationBuilder.DropTable(
            name: "Invites");
    }
}
