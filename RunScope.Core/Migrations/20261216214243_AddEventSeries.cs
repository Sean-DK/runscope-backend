using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RunScope.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddEventSeries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "RouteId",
                table: "Events",
                type: "uniqueidentifier",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier");

            migrationBuilder.AddColumn<double>(
                name: "DistanceMeters",
                table: "Events",
                type: "float",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsManual",
                table: "Events",
                type: "bit",
                nullable: false,
                defaultValue: false);

            // Nullable to start with: existing runs are given an event below first
            migrationBuilder.AddColumn<Guid>(
                name: "SeriesId",
                table: "Events",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SplitsComputedAt",
                table: "Events",
                type: "datetime2",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "EventSeries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventSeries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_EventSeries_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RunSplits",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EventId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Unit = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Index = table.Column<int>(type: "int", nullable: false),
                    DistanceMeters = table.Column<double>(type: "float", nullable: false),
                    Seconds = table.Column<double>(type: "float", nullable: false),
                    IsFull = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunSplits", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RunSplits_Events_EventId",
                        column: x => x.EventId,
                        principalTable: "Events",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Every existing run joins an event named after its route, one per
            // runner per route name. Runners can move them around afterwards.
            migrationBuilder.Sql(@"
INSERT INTO EventSeries (Id, UserId, Name, CreatedAt, UpdatedAt)
SELECT NEWID(), x.UserId, x.Name, x.FirstRun, SYSUTCDATETIME()
FROM (
    SELECT e.UserId, LEFT(r.Name, 120) AS Name, MIN(e.CreatedAt) AS FirstRun
    FROM Events e
    JOIN Routes r ON r.Id = e.RouteId
    GROUP BY e.UserId, LEFT(r.Name, 120)
) x;

UPDATE e
SET SeriesId = s.Id
FROM Events e
JOIN Routes r ON r.Id = e.RouteId
JOIN EventSeries s ON s.UserId = e.UserId AND s.Name = LEFT(r.Name, 120);
");

            migrationBuilder.AlterColumn<Guid>(
                name: "SeriesId",
                table: "Events",
                type: "uniqueidentifier",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Events_SeriesId",
                table: "Events",
                column: "SeriesId");

            migrationBuilder.CreateIndex(
                name: "IX_EventSeries_UserId_Name",
                table: "EventSeries",
                columns: new[] { "UserId", "Name" });

            migrationBuilder.CreateIndex(
                name: "IX_RunSplits_EventId_Unit_Index",
                table: "RunSplits",
                columns: new[] { "EventId", "Unit", "Index" });

            migrationBuilder.AddForeignKey(
                name: "FK_Events_EventSeries_SeriesId",
                table: "Events",
                column: "SeriesId",
                principalTable: "EventSeries",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Hand-added runs have no route, which the old schema can't hold
            migrationBuilder.Sql("DELETE FROM Events WHERE RouteId IS NULL;");

            migrationBuilder.DropForeignKey(
                name: "FK_Events_EventSeries_SeriesId",
                table: "Events");

            migrationBuilder.DropTable(
                name: "EventSeries");

            migrationBuilder.DropTable(
                name: "RunSplits");

            migrationBuilder.DropIndex(
                name: "IX_Events_SeriesId",
                table: "Events");

            migrationBuilder.DropColumn(
                name: "DistanceMeters",
                table: "Events");

            migrationBuilder.DropColumn(
                name: "IsManual",
                table: "Events");

            migrationBuilder.DropColumn(
                name: "SeriesId",
                table: "Events");

            migrationBuilder.DropColumn(
                name: "SplitsComputedAt",
                table: "Events");

            migrationBuilder.AlterColumn<Guid>(
                name: "RouteId",
                table: "Events",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);
        }
    }
}
