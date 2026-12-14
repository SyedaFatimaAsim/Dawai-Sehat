using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DawaiSehat.Reminder.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWelcome : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "welcome_attempts",
                table: "patients",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "welcomed_at",
                table: "patients",
                type: "timestamp with time zone",
                nullable: true);

            // Backfill: every patient that exists NOW already knows the service, so mark them as welcomed.
            // Without this the first scheduler tick after deploy would send the welcome to all existing patients.
            migrationBuilder.Sql("UPDATE patients SET welcomed_at = now() WHERE welcomed_at IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "welcome_attempts",
                table: "patients");

            migrationBuilder.DropColumn(
                name: "welcomed_at",
                table: "patients");
        }
    }
}
