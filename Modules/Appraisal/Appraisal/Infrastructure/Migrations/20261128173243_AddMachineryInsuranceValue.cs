using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Appraisal.infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMachineryInsuranceValue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "MachineryInsuranceValue",
                schema: "appraisal",
                table: "ValuationAnalyses",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "InsuranceValue",
                schema: "appraisal",
                table: "MachineCostItems",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MachineryInsuranceValue",
                schema: "appraisal",
                table: "ValuationAnalyses");

            migrationBuilder.DropColumn(
                name: "InsuranceValue",
                schema: "appraisal",
                table: "MachineCostItems");
        }
    }
}
