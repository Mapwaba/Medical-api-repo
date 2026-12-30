namespace LandaDoc.Shared.Models;

// Mobile money fees, both added on top of the doctor's price so the doctor receives all of it
// (decided 2026-11-26): LandaDoc's 1% service fee, then Makuta's 3%. LandaDoc asks Makuta for
// price + its 1%, and Makuta adds its own fee to that ("ADD" mode), so Makuta's 3% is worked out on
// price + 1%. The real Makuta fee is the one Makuta returns; Estimate is for showing the patient
// the total before they pay.
public static class MobileMoneyFees
{
    public const decimal LandaDocPercent = 1m;
    public const decimal MakutaPercent = 3m;

    public static decimal LandaDocFee(decimal price) => Percent(price, LandaDocPercent);

    // What LandaDoc asks Makuta to collect: the price plus LandaDoc's fee
    public static decimal AmountToCollect(decimal price) => price + LandaDocFee(price);

    public static (decimal LandaDocFee, decimal MakutaFee, decimal Total) Estimate(decimal price)
    {
        var landaDoc = LandaDocFee(price);
        var makuta = Percent(price + landaDoc, MakutaPercent);
        return (landaDoc, makuta, price + landaDoc + makuta);
    }

    // ── Cash at the clinic (decided 2026-12-23) ──────────────────────────────────────────
    // The patient pays a 40% deposit online (mobile money or card) to confirm the booking and the
    // rest in cash to the doctor. LandaDoc's 1% is on the whole price, collected with the deposit
    // (the cash never passes through LandaDoc), and Makuta's fee is on what it collects. The
    // deposit follows the cancellation rule like a full payment: kept by the doctor when the
    // patient cancels late or doesn't come.
    public const decimal CashDepositPercent = 40m;

    public static decimal CashDeposit(decimal price) => Percent(price, CashDepositPercent);

    public static (decimal Deposit, decimal LandaDocFee, decimal MakutaFee, decimal Total, decimal CashDue) EstimateDeposit(decimal price)
    {
        var deposit = CashDeposit(price);
        var landaDoc = LandaDocFee(price);
        var makuta = Percent(deposit + landaDoc, MakutaPercent);
        return (deposit, landaDoc, makuta, deposit + landaDoc + makuta, price - deposit);
    }

    private static decimal Percent(decimal amount, decimal percent) =>
        Math.Round(amount * percent / 100m, 2, MidpointRounding.AwayFromZero);
}
