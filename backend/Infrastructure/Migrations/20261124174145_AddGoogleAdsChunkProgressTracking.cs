using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dashboard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddGoogleAdsChunkProgressTracking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "LastCompletedChunkEndDate",
                table: "Platforms",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "SyncRangeEndDate",
                table: "Platforms",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "SyncRangeStartDate",
                table: "Platforms",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastCompletedChunkEndDate",
                table: "Platforms");

            migrationBuilder.DropColumn(
                name: "SyncRangeEndDate",
                table: "Platforms");

            migrationBuilder.DropColumn(
                name: "SyncRangeStartDate",
                table: "Platforms");
        }
    }
}
