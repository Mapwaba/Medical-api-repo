using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LandaDoc.Payment.Migrations
{
    /// <inheritdoc />
    public partial class AddMakutaFeeBreakdown : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "amount_credited",
                table: "mobile_money_attempts",
                type: "numeric(10,2)",
                precision: 10,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "amount_debited",
                table: "mobile_money_attempts",
                type: "numeric(10,2)",
                precision: 10,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "fee",
                table: "mobile_money_attempts",
                type: "numeric(10,2)",
                precision: 10,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "fee_mode",
                table: "mobile_money_attempts",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "amount_credited",
                table: "mobile_money_attempts");

            migrationBuilder.DropColumn(
                name: "amount_debited",
                table: "mobile_money_attempts");

            migrationBuilder.DropColumn(
                name: "fee",
                table: "mobile_money_attempts");

            migrationBuilder.DropColumn(
                name: "fee_mode",
                table: "mobile_money_attempts");
        }
    }
}
