using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DawaiSehat.Care.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRetentionIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_processed_events_processed_at",
                table: "processed_events",
                column: "processed_at");

            migrationBuilder.CreateIndex(
                name: "ix_outbox_messages_sent",
                table: "outbox_messages",
                column: "sent_at",
                filter: "sent_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_dose_status_scheduled_at",
                table: "dose_status",
                column: "scheduled_at");

            migrationBuilder.CreateIndex(
                name: "ix_caregiver_alerts_created_at",
                table: "caregiver_alerts",
                column: "created_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_processed_events_processed_at",
                table: "processed_events");

            migrationBuilder.DropIndex(
                name: "ix_outbox_messages_sent",
                table: "outbox_messages");

            migrationBuilder.DropIndex(
                name: "ix_dose_status_scheduled_at",
                table: "dose_status");

            migrationBuilder.DropIndex(
                name: "ix_caregiver_alerts_created_at",
                table: "caregiver_alerts");
        }
    }
}
