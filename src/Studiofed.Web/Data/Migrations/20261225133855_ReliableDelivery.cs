using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261225133855_ReliableDelivery : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "MediaCheckUtc",
            table: "RemotePosts",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "MediaChecks",
            table: "RemotePosts",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "PendingMedia",
            table: "RemotePosts",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "IdChangedUtc",
            table: "RemoteActors",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "OutgoingEmails",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Recipient = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                Subject = table.Column<string>(type: "text", nullable: false),
                Body = table.Column<string>(type: "text", nullable: false),
                Topic = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                Bulk = table.Column<bool>(type: "boolean", nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false),
                NextAttemptUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastError = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OutgoingEmails", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "ServerFailures",
            columns: table => new
            {
                Host = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                Days = table.Column<int>(type: "integer", nullable: false),
                LastDay = table.Column<DateOnly>(type: "date", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ServerFailures", x => x.Host);
            });

        migrationBuilder.CreateIndex(
            name: "IX_RemotePosts_MediaCheckUtc",
            table: "RemotePosts",
            column: "MediaCheckUtc",
            filter: "\"MediaCheckUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_OutgoingEmails_Bulk_NextAttemptUtc",
            table: "OutgoingEmails",
            columns: new[] { "Bulk", "NextAttemptUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_OutgoingEmails_Topic",
            table: "OutgoingEmails",
            column: "Topic",
            filter: "\"Topic\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "OutgoingEmails");

        migrationBuilder.DropTable(
            name: "ServerFailures");

        migrationBuilder.DropIndex(
            name: "IX_RemotePosts_MediaCheckUtc",
            table: "RemotePosts");

        migrationBuilder.DropColumn(
            name: "MediaCheckUtc",
            table: "RemotePosts");

        migrationBuilder.DropColumn(
            name: "MediaChecks",
            table: "RemotePosts");

        migrationBuilder.DropColumn(
            name: "PendingMedia",
            table: "RemotePosts");

        migrationBuilder.DropColumn(
            name: "IdChangedUtc",
            table: "RemoteActors");
    }
}
