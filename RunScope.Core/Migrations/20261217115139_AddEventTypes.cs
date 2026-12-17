using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RunScope.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddEventTypes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "CustomDistanceMeters",
                table: "EventSeries",
                type: "float",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Type",
                table: "EventSeries",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Training");

            migrationBuilder.CreateIndex(
                name: "IX_EventSeries_UserId_Type",
                table: "EventSeries",
                columns: new[] { "UserId", "Type" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_EventSeries_UserId_Type",
                table: "EventSeries");

            migrationBuilder.DropColumn(
                name: "CustomDistanceMeters",
                table: "EventSeries");

            migrationBuilder.DropColumn(
                name: "Type",
                table: "EventSeries");
        }
    }
}
