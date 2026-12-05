using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Appraisal.infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAppraisalReportBooks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The intro's three texts are gone: the book prints the system's own intro (and a section replaces it), so the table keeps only the format and the sections.
            // AppraisalReportIntros exists only on main (not on release/v6.0 or v6.1), so no UAT / PRD row is lost.
            migrationBuilder.DropPrimaryKey(
                name: "PK_AppraisalReportIntros",
                schema: "appraisal",
                table: "AppraisalReportIntros");

            migrationBuilder.RenameTable(
                name: "AppraisalReportIntros",
                schema: "appraisal",
                newName: "AppraisalReportBooks",
                newSchema: "appraisal");

            migrationBuilder.AddPrimaryKey(
                name: "PK_AppraisalReportBooks",
                schema: "appraisal",
                table: "AppraisalReportBooks",
                column: "Id");

            migrationBuilder.RenameIndex(
                name: "IX_AppraisalReportIntros_AppraisalId",
                schema: "appraisal",
                table: "AppraisalReportBooks",
                newName: "IX_AppraisalReportBooks_AppraisalId");

            migrationBuilder.DropColumn(
                name: "Assignment",
                schema: "appraisal",
                table: "AppraisalReportBooks");

            migrationBuilder.DropColumn(
                name: "PropertyCharacteristics",
                schema: "appraisal",
                table: "AppraisalReportBooks");

            migrationBuilder.DropColumn(
                name: "ValuationPurpose",
                schema: "appraisal",
                table: "AppraisalReportBooks");

            migrationBuilder.AddColumn<string>(
                name: "HiddenPartKeys",
                schema: "appraisal",
                table: "AppraisalReportBooks",
                type: "nvarchar(400)",
                maxLength: 400,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReportFormat",
                schema: "appraisal",
                table: "AppraisalReportBooks",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "Full");

            migrationBuilder.CreateTable(
                name: "AppraisalReportSections",
                schema: "appraisal",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false, defaultValueSql: "NEWSEQUENTIALID()"),
                    AppraisalReportBookId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Title = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ContentJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    AnchorPartKey = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    ReplacesPartKey = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    StartNewPage = table.Column<bool>(type: "bit", nullable: false, defaultValue: true),
                    Orientation = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false, defaultValue: "Portrait"),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedBy = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    CreatedWorkstation = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    UpdatedBy = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    UpdatedWorkstation = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppraisalReportSections", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AppraisalReportSections_AppraisalReportBooks_AppraisalReportBookId",
                        column: x => x.AppraisalReportBookId,
                        principalSchema: "appraisal",
                        principalTable: "AppraisalReportBooks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AppraisalReportSections_AppraisalReportBookId",
                schema: "appraisal",
                table: "AppraisalReportSections",
                column: "AppraisalReportBookId");

            migrationBuilder.CreateIndex(
                name: "UX_AppraisalReportSections_Book_ReplacesPartKey",
                schema: "appraisal",
                table: "AppraisalReportSections",
                columns: new[] { "AppraisalReportBookId", "ReplacesPartKey" },
                unique: true,
                filter: "[ReplacesPartKey] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AppraisalReportSections",
                schema: "appraisal");

            migrationBuilder.DropColumn(
                name: "HiddenPartKeys",
                schema: "appraisal",
                table: "AppraisalReportBooks");

            migrationBuilder.DropColumn(
                name: "ReportFormat",
                schema: "appraisal",
                table: "AppraisalReportBooks");

            migrationBuilder.AddColumn<string>(
                name: "Assignment",
                schema: "appraisal",
                table: "AppraisalReportBooks",
                type: "nvarchar(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PropertyCharacteristics",
                schema: "appraisal",
                table: "AppraisalReportBooks",
                type: "nvarchar(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ValuationPurpose",
                schema: "appraisal",
                table: "AppraisalReportBooks",
                type: "nvarchar(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.RenameIndex(
                name: "IX_AppraisalReportBooks_AppraisalId",
                schema: "appraisal",
                table: "AppraisalReportBooks",
                newName: "IX_AppraisalReportIntros_AppraisalId");

            migrationBuilder.DropPrimaryKey(
                name: "PK_AppraisalReportBooks",
                schema: "appraisal",
                table: "AppraisalReportBooks");

            migrationBuilder.RenameTable(
                name: "AppraisalReportBooks",
                schema: "appraisal",
                newName: "AppraisalReportIntros",
                newSchema: "appraisal");

            migrationBuilder.AddPrimaryKey(
                name: "PK_AppraisalReportIntros",
                schema: "appraisal",
                table: "AppraisalReportIntros",
                column: "Id");
        }
    }
}
