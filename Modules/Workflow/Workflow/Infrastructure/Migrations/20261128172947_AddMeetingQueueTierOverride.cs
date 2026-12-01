using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Workflow.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMeetingQueueTierOverride : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CriterionTier",
                schema: "workflow",
                table: "MeetingQueueItems",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "OverriddenAt",
                schema: "workflow",
                table: "MeetingQueueItems",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OverriddenBy",
                schema: "workflow",
                table: "MeetingQueueItems",
                type: "nvarchar(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OverrideReason",
                schema: "workflow",
                table: "MeetingQueueItems",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CriterionTier",
                schema: "workflow",
                table: "MeetingQueueItems");

            migrationBuilder.DropColumn(
                name: "OverriddenAt",
                schema: "workflow",
                table: "MeetingQueueItems");

            migrationBuilder.DropColumn(
                name: "OverriddenBy",
                schema: "workflow",
                table: "MeetingQueueItems");

            migrationBuilder.DropColumn(
                name: "OverrideReason",
                schema: "workflow",
                table: "MeetingQueueItems");
        }
    }
}
