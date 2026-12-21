using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DawaiSehat.Prescription.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddStrengthMismatch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "strength_mismatch",
                table: "prescription_items",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "strength_mismatch",
                table: "prescription_items");
        }
    }
}
