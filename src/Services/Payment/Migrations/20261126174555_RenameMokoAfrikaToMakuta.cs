using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LandaDoc.Payment.Migrations
{
    // Mobile money moved from Moko Afrika (FreshPay) to Makuta: PaymentProvider.MokoAfrika became
    // PaymentProvider.Makuta. Providers are stored as text, so rows already saved are renamed too
    // (no schema change).
    /// <inheritdoc />
    public partial class RenameMokoAfrikaToMakuta : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("UPDATE payments SET provider = 'Makuta' WHERE provider = 'MokoAfrika';");
            migrationBuilder.Sql("UPDATE refunds SET provider = 'Makuta' WHERE provider = 'MokoAfrika';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("UPDATE payments SET provider = 'MokoAfrika' WHERE provider = 'Makuta';");
            migrationBuilder.Sql("UPDATE refunds SET provider = 'MokoAfrika' WHERE provider = 'Makuta';");
        }
    }
}
