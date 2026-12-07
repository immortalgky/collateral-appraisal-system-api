using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Appraisal.infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SplitProjectUnitFloorIntoNumberAndLevel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "Floor",
                schema: "appraisal",
                table: "ProjectUnits",
                newName: "FloorLevel");

            migrationBuilder.AddColumn<string>(
                name: "FloorNumber",
                schema: "appraisal",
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
                schema: "appraisal",
                table: "ProjectUnits");

            migrationBuilder.RenameColumn(
                name: "FloorLevel",
                schema: "appraisal",
                table: "ProjectUnits",
                newName: "Floor");
        }
    }
}
