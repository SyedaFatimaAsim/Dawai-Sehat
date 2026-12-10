using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DawaiSehat.Care.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCaregiverAlerts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "caregiver_alerts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    caregiver_id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    type = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    dose_id = table.Column<Guid>(type: "uuid", nullable: true),
                    scheduled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    medicines = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    whatsapp_sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    whatsapp_attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_caregiver_alerts", x => x.id);
                    table.CheckConstraint("ck_caregiver_alerts_type", "type IN ('Missed', 'Unwell')");
                    table.ForeignKey(
                        name: "FK_caregiver_alerts_caregivers_caregiver_id",
                        column: x => x.caregiver_id,
                        principalTable: "caregivers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_caregiver_alerts_patients_patient_id",
                        column: x => x.patient_id,
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "processed_events",
                columns: table => new
                {
                    event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    processed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_processed_events", x => x.event_id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_caregiver_alerts_caregiver_created",
                table: "caregiver_alerts",
                columns: new[] { "caregiver_id", "created_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_caregiver_alerts_patient_id",
                table: "caregiver_alerts",
                column: "patient_id");

            migrationBuilder.CreateIndex(
                name: "ix_caregiver_alerts_unsent",
                table: "caregiver_alerts",
                column: "created_at",
                filter: "whatsapp_sent_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ux_caregiver_alerts_source_event_id",
                table: "caregiver_alerts",
                column: "source_event_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "caregiver_alerts");

            migrationBuilder.DropTable(
                name: "processed_events");
        }
    }
}
