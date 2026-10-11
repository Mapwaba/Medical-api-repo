using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LandaDoc.Notification.Migrations
{
    /// <inheritdoc />
    public partial class TrackInsurancePaidBookings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "paid_by_insurance",
                table: "appointment_pending_projections",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "paid_by_insurance",
                table: "appointment_pending_projections");
        }
    }
}
