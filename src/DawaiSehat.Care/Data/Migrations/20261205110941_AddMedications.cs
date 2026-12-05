using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DawaiSehat.Care.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMedications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "medications",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    strength = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    dose_quantity = table.Column<decimal>(type: "numeric(5,2)", nullable: false),
                    instructions = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    start_date = table.Column<DateOnly>(type: "date", nullable: false),
                    end_date = table.Column<DateOnly>(type: "date", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_medications", x => x.id);
                    table.CheckConstraint("ck_medications_dose_quantity", "dose_quantity > 0 AND dose_quantity <= 20");
                    table.CheckConstraint("ck_medications_end_date", "end_date IS NULL OR end_date >= start_date");
                    table.CheckConstraint("ck_medications_instructions", "instructions IN ('before_food', 'after_food', 'any_time')");
                    table.ForeignKey(
                        name: "FK_medications_patients_patient_id",
                        column: x => x.patient_id,
                        principalTable: "patients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "medication_schedules",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    medication_id = table.Column<Guid>(type: "uuid", nullable: false),
                    time_of_day = table.Column<TimeOnly>(type: "time", nullable: false),
                    days_of_week = table.Column<short[]>(type: "smallint[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_medication_schedules", x => x.id);
                    table.CheckConstraint("ck_medication_schedules_days_of_week", "cardinality(days_of_week) BETWEEN 1 AND 7");
                    table.ForeignKey(
                        name: "FK_medication_schedules_medications_medication_id",
                        column: x => x.medication_id,
                        principalTable: "medications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ux_medication_schedules_medication_time",
                table: "medication_schedules",
                columns: new[] { "medication_id", "time_of_day" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_medications_patient_id",
                table: "medications",
                column: "patient_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "medication_schedules");

            migrationBuilder.DropTable(
                name: "medications");
        }
    }
}
