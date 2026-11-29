using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Appraisal.infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMachineryMarketDemandLevel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MarketDemandLevel",
                schema: "appraisal",
                table: "MachineryAppraisalSummaries",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MarketDemandLevelOther",
                schema: "appraisal",
                table: "MachineryAppraisalSummaries",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MarketDemandLevel",
                schema: "appraisal",
                table: "MachineryAppraisalSummaries");

            migrationBuilder.DropColumn(
                name: "MarketDemandLevelOther",
                schema: "appraisal",
                table: "MachineryAppraisalSummaries");
        }
    }
}
