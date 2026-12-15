using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VideoOzet.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPlanningBriefAndSuggestedDirective : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "OnerilenUretimTalimati",
                table: "SeriPlanlari",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "PlanlamaBrifi",
                table: "content_requests",
                type: "text",
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OnerilenUretimTalimati",
                table: "SeriPlanlari");

            migrationBuilder.DropColumn(
                name: "PlanlamaBrifi",
                table: "content_requests");
        }
    }
}
