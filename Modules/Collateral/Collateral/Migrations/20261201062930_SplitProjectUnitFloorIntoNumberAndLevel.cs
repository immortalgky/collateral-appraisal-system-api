using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Collateral.Migrations
{
    /// <inheritdoc />
    public partial class SplitProjectUnitFloorIntoNumberAndLevel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "Floor",
                schema: "collateral",
                table: "ProjectUnits",
                newName: "FloorLevel");

            migrationBuilder.AddColumn<string>(
                name: "FloorNumber",
                schema: "collateral",
                table: "ProjectUnits",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FloorNumber",
                schema: "collateral",
                table: "ProjectUnits");

            migrationBuilder.RenameColumn(
                name: "FloorLevel",
                schema: "collateral",
                table: "ProjectUnits",
                newName: "Floor");
        }
    }
}
