using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DawaiSehat.Reminder.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddReplyRetry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "handle_attempts",
                table: "inbound_messages",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "handled_at",
                table: "inbound_messages",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_attempt_at",
                table: "inbound_messages",
                type: "timestamp with time zone",
                nullable: true);

            // History is never replayed: every message stored before this migration counts as handled (no old reply is answered again).
            migrationBuilder.Sql("UPDATE inbound_messages SET handled_at = received_at WHERE handled_at IS NULL;");

            // Created AFTER the backfill: the index starts almost empty instead of being built over every old row and then emptied.
            migrationBuilder.CreateIndex(
                name: "ix_inbound_messages_unhandled",
                table: "inbound_messages",
                columns: new[] { "received_at", "handle_attempts" },
                filter: "handled_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_inbound_messages_unhandled",
                table: "inbound_messages");

            migrationBuilder.DropColumn(
                name: "handle_attempts",
                table: "inbound_messages");

            migrationBuilder.DropColumn(
                name: "handled_at",
                table: "inbound_messages");

            migrationBuilder.DropColumn(
                name: "last_attempt_at",
                table: "inbound_messages");
        }
    }
}
