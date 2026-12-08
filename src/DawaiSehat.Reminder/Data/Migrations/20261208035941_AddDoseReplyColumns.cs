using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DawaiSehat.Reminder.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDoseReplyColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "responded_at",
                table: "dose_events",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "response_intent",
                table: "dose_events",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "responded_at",
                table: "dose_events");

            migrationBuilder.DropColumn(
                name: "response_intent",
                table: "dose_events");
        }
    }
}
