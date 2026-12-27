using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dashboard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPurchasesAndLeadsToAdDailyMetrics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Leads",
                table: "AdDailyMetrics",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Purchases",
                table: "AdDailyMetrics",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Leads",
                table: "AdDailyMetrics");

            migrationBuilder.DropColumn(
                name: "Purchases",
                table: "AdDailyMetrics");
        }
    }
}
