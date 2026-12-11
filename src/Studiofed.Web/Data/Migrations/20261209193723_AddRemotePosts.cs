using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261209193723_AddRemotePosts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "RemotePosts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Uri = table.Column<string>(type: "text", nullable: false),
                RemoteActorId = table.Column<Guid>(type: "uuid", nullable: false),
                Url = table.Column<string>(type: "text", nullable: true),
                Content = table.Column<string>(type: "text", nullable: false),
                ContentWarning = table.Column<string>(type: "text", nullable: true),
                Sensitive = table.Column<bool>(type: "boolean", nullable: false),
                Tags = table.Column<List<string>>(type: "text[]", nullable: false),
                Visibility = table.Column<string>(type: "text", nullable: false),
                PublishedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ReceivedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RemotePosts", x => x.Id);
                table.ForeignKey(
                    name: "FK_RemotePosts_RemoteActors_RemoteActorId",
                    column: x => x.RemoteActorId,
                    principalTable: "RemoteActors",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "RemotePostMedia",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RemotePostId = table.Column<Guid>(type: "uuid", nullable: false),
                Position = table.Column<int>(type: "integer", nullable: false),
                Url = table.Column<string>(type: "text", nullable: false),
                MediaType = table.Column<string>(type: "text", nullable: true),
                Kind = table.Column<string>(type: "text", nullable: false),
                Width = table.Column<int>(type: "integer", nullable: true),
                Height = table.Column<int>(type: "integer", nullable: true),
                BlurHash = table.Column<string>(type: "text", nullable: true),
                AltText = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RemotePostMedia", x => x.Id);
                table.ForeignKey(
                    name: "FK_RemotePostMedia_RemotePosts_RemotePostId",
                    column: x => x.RemotePostId,
                    principalTable: "RemotePosts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_RemotePostMedia_RemotePostId_Position",
            table: "RemotePostMedia",
            columns: new[] { "RemotePostId", "Position" });

        migrationBuilder.CreateIndex(
            name: "IX_RemotePosts_PublishedUtc",
            table: "RemotePosts",
            column: "PublishedUtc");

        migrationBuilder.CreateIndex(
            name: "IX_RemotePosts_RemoteActorId_PublishedUtc",
            table: "RemotePosts",
            columns: new[] { "RemoteActorId", "PublishedUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_RemotePosts_Uri",
            table: "RemotePosts",
            column: "Uri",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "RemotePostMedia");

        migrationBuilder.DropTable(
            name: "RemotePosts");
    }
}
