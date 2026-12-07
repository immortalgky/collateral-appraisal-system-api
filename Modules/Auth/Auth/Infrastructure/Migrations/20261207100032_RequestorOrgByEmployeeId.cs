using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Auth.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RequestorOrgByEmployeeId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AoCode",
                schema: "auth",
                table: "AspNetUsers");

            migrationBuilder.CreateIndex(
                name: "IX_Officers_OfficerId",
                schema: "auth",
                table: "Officers",
                column: "OfficerId",
                unique: true,
                filter: "[OfficerId] IS NOT NULL AND [OfficerId] <> ''");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Officers_OfficerId",
                schema: "auth",
                table: "Officers");

            migrationBuilder.AddColumn<string>(
                name: "AoCode",
                schema: "auth",
                table: "AspNetUsers",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: true);
        }
    }
}
