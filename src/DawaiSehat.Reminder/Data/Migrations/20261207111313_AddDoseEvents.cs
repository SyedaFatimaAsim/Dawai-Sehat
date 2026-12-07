using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DawaiSehat.Reminder.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDoseEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "opted_out_at",
                table: "patients",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "dose_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    scheduled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    medicines = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    reminders_sent = table.Column<int>(type: "integer", nullable: false),
                    last_sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dose_events", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_dose_events_pending_scheduled_at",
                table: "dose_events",
                column: "scheduled_at",
                filter: "status = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "ux_dose_events_patient_id_scheduled_at",
                table: "dose_events",
                columns: new[] { "patient_id", "scheduled_at" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "dose_events");

            migrationBuilder.DropColumn(
                name: "opted_out_at",
                table: "patients");
        }
    }
}
