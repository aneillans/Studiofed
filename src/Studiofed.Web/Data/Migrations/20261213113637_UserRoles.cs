using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <summary>Replaces the IsAdmin flag with a role (User, Moderator, Admin); admins stay admins.</summary>
public partial class _20261213113637_UserRoles : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Role",
            table: "LocalUsers",
            type: "character varying(16)",
            maxLength: 16,
            nullable: false,
            defaultValue: "User");

        migrationBuilder.Sql("""UPDATE "LocalUsers" SET "Role" = 'Admin' WHERE "IsAdmin";""");

        migrationBuilder.DropColumn(
            name: "IsAdmin",
            table: "LocalUsers");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "IsAdmin",
            table: "LocalUsers",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        // Moderators become ordinary users: the old schema has no such role.
        migrationBuilder.Sql("""UPDATE "LocalUsers" SET "IsAdmin" = TRUE WHERE "Role" = 'Admin';""");

        migrationBuilder.DropColumn(
            name: "Role",
            table: "LocalUsers");
    }
}
