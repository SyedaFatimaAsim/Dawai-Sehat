using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DawaiSehat.Prescription.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddStrengthUnverifiedAndFormMismatch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "form_mismatch",
                table: "prescription_items",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "strength_unverified",
                table: "prescription_items",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "form_mismatch",
                table: "prescription_items");

            migrationBuilder.DropColumn(
                name: "strength_unverified",
                table: "prescription_items");
        }
    }
}
