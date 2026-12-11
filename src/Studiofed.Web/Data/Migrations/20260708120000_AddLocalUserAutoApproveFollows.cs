using Studiofed.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Studiofed.Web.Data.Migrations
{
    [DbContext(typeof(AppDbContext))]
    [Migration("20260708120000_AddLocalUserAutoApproveFollows")]
    public partial class AddLocalUserAutoApproveFollows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AutoApproveFollows",
                table: "LocalUsers",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AutoApproveFollows",
                table: "LocalUsers");
        }
    }
}
