using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Appraisal.infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAppraisalReportIntros : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Assignment",
                schema: "appraisal",
                table: "MachineryAppraisalSummaries");

            migrationBuilder.DropColumn(
                name: "PropertyCharacteristics",
                schema: "appraisal",
                table: "MachineryAppraisalSummaries");

            migrationBuilder.DropColumn(
                name: "ValuationPurpose",
                schema: "appraisal",
                table: "MachineryAppraisalSummaries");

            migrationBuilder.CreateTable(
                name: "AppraisalReportIntros",
                schema: "appraisal",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false, defaultValueSql: "NEWSEQUENTIALID()"),
                    AppraisalId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Assignment = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    ValuationPurpose = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    PropertyCharacteristics = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedBy = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    CreatedWorkstation = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    UpdatedBy = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    UpdatedWorkstation = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppraisalReportIntros", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AppraisalReportIntros_AppraisalId",
                schema: "appraisal",
                table: "AppraisalReportIntros",
                column: "AppraisalId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AppraisalReportIntros",
                schema: "appraisal");

            migrationBuilder.AddColumn<string>(
                name: "Assignment",
                schema: "appraisal",
                table: "MachineryAppraisalSummaries",
                type: "nvarchar(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PropertyCharacteristics",
                schema: "appraisal",
                table: "MachineryAppraisalSummaries",
                type: "nvarchar(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ValuationPurpose",
                schema: "appraisal",
                table: "MachineryAppraisalSummaries",
                type: "nvarchar(4000)",
                maxLength: 4000,
                nullable: true);
        }
    }
}
