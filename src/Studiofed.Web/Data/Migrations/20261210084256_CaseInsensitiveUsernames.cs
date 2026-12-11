using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210084256_CaseInsensitiveUsernames : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Usernames keep the case people typed but are unique ignoring it (sign-up already checks; this closes the
        // race between two sign-ups). EF can't model an expression index, so it's SQL only. Stop with a clear message,
        // rather than a constraint error, if earlier data already clashes.
        migrationBuilder.Sql("""
            DO $$
            BEGIN
                IF EXISTS (SELECT 1 FROM "LocalUsers" GROUP BY lower("Username") HAVING count(*) > 1) THEN
                    RAISE EXCEPTION 'Two or more LocalUsers share a username ignoring case; rename one before applying this migration.';
                END IF;
            END $$;
            """);
        migrationBuilder.Sql("""CREATE UNIQUE INDEX "IX_LocalUsers_Username_Lower" ON "LocalUsers" (lower("Username"));""");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_LocalUsers_Username_Lower";""");
    }
}
