using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20270101203041_RemoteActorAliases : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "RemoteActorAliases",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RemoteActorId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RemoteActorAliases", x => x.Id);
                table.ForeignKey(
                    name: "FK_RemoteActorAliases_RemoteActors_RemoteActorId",
                    column: x => x.RemoteActorId,
                    principalTable: "RemoteActors",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_RemoteActorAliases_RemoteActorId",
            table: "RemoteActorAliases",
            column: "RemoteActorId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "RemoteActorAliases");
    }
}
