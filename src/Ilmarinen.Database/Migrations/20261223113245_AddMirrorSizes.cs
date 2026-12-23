using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ilmarinen.Database.Migrations
{
    /// <inheritdoc />
    public partial class AddMirrorSizes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "FetchedBytes",
                table: "Jobs",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "FetchedBytes",
                table: "JobRuns",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MirrorSizes",
                columns: table => new
                {
                    MirrorId = table.Column<string>(type: "text", nullable: false),
                    Bytes = table.Column<long>(type: "bigint", nullable: false),
                    MeasuredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MirrorSizes", x => x.MirrorId);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MirrorSizes");

            migrationBuilder.DropColumn(
                name: "FetchedBytes",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "FetchedBytes",
                table: "JobRuns");
        }
    }
}
