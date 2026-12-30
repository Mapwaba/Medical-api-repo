using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LandaDoc.Appointment.Migrations
{
    /// <inheritdoc />
    public partial class OneActiveBookingPerSlot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_appointments_doctor_id_slot_start",
                table: "appointments");

            migrationBuilder.CreateIndex(
                name: "ux_appointments_active_slot",
                table: "appointments",
                columns: new[] { "doctor_id", "slot_start" },
                unique: true,
                filter: "status <> 'Cancelled'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_appointments_active_slot",
                table: "appointments");

            migrationBuilder.CreateIndex(
                name: "IX_appointments_doctor_id_slot_start",
                table: "appointments",
                columns: new[] { "doctor_id", "slot_start" });
        }
    }
}
