using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RunScope.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddTrackingSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "TrackerId",
                table: "Events",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TrackingSource",
                table: "Events",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Phone");

            migrationBuilder.CreateIndex(
                name: "IX_Events_TrackerId",
                table: "Events",
                column: "TrackerId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Events_TrackerId",
                table: "Events");

            migrationBuilder.DropColumn(
                name: "TrackerId",
                table: "Events");

            migrationBuilder.DropColumn(
                name: "TrackingSource",
                table: "Events");
        }
    }
}
