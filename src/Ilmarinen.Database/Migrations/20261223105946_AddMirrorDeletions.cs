using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ilmarinen.Database.Migrations
{
    /// <inheritdoc />
    public partial class AddMirrorDeletions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "WorkspaceName",
                table: "WorkspaceDeletions",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.AddColumn<string>(
                name: "MirrorId",
                table: "WorkspaceDeletions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Repository",
                table: "WorkspaceDeletions",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MirrorId",
                table: "WorkspaceDeletions");

            migrationBuilder.DropColumn(
                name: "Repository",
                table: "WorkspaceDeletions");

            migrationBuilder.AlterColumn<string>(
                name: "WorkspaceName",
                table: "WorkspaceDeletions",
                type: "text",
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);
        }
    }
}
