using System.Security.Claims;

namespace LandaDoc.Shared.Models;

// Which ways to pay are offered (decided 2026-11-26): card (Visa / Mastercard) goes through Makuta
// for every payer, in the DRC or abroad; mobile money through Makuta; insurance. Stripe is no
// longer offered for new payments (its webhook and refunds stay for payments made before). The
// payer's country (ISO code in the access token's ClaimTypes.Country claim) is kept for reading
// their phone number.
public static class PaymentMethods
{
    public const string CountryClaim = ClaimTypes.Country;

    // Card through Stripe: no longer offered
    public static bool CardAllowed(string? country) => false;

    // Card (Visa / Mastercard) through Makuta: every payer
    public static bool MakutaCardAllowed(string? country) => true;

    public static bool IsAllowed(PaymentProvider provider, string? country) => provider switch
    {
        PaymentProvider.Stripe => CardAllowed(country),
        PaymentProvider.MakutaCard => MakutaCardAllowed(country),
        _ => true,
    };
}
