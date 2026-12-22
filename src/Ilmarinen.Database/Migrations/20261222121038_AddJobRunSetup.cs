using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ilmarinen.Database.Migrations
{
    /// <inheritdoc />
    public partial class AddJobRunSetup : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "CheckoutSeconds",
                table: "JobRuns",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "FetchSeconds",
                table: "JobRuns",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "FreeBytesAtEnd",
                table: "JobRuns",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "FreeBytesAtStart",
                table: "JobRuns",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "LoadScriptSeconds",
                table: "JobRuns",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "MakeRoomSeconds",
                table: "JobRuns",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "SetupSeconds",
                table: "JobRuns",
                type: "double precision",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CheckoutSeconds",
                table: "JobRuns");

            migrationBuilder.DropColumn(
                name: "FetchSeconds",
                table: "JobRuns");

            migrationBuilder.DropColumn(
                name: "FreeBytesAtEnd",
                table: "JobRuns");

            migrationBuilder.DropColumn(
                name: "FreeBytesAtStart",
                table: "JobRuns");

            migrationBuilder.DropColumn(
                name: "LoadScriptSeconds",
                table: "JobRuns");

            migrationBuilder.DropColumn(
                name: "MakeRoomSeconds",
                table: "JobRuns");

            migrationBuilder.DropColumn(
                name: "SetupSeconds",
                table: "JobRuns");
        }
    }
}
