using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DawaiSehat.Prescription.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddExtractionFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "failure_reason",
                table: "prescriptions",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "duration",
                table: "prescription_items",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "food_instruction",
                table: "prescription_items",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "strength",
                table: "prescription_items",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(50)",
                oldMaxLength: 50,
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "failure_reason", table: "prescriptions");
            migrationBuilder.DropColumn(name: "duration", table: "prescription_items");
            migrationBuilder.DropColumn(name: "food_instruction", table: "prescription_items");

            migrationBuilder.AlterColumn<string>(
                name: "strength",
                table: "prescription_items",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(100)",
                oldMaxLength: 100,
                oldNullable: true);
        }
    }
}
