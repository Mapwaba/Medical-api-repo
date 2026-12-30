using LandaDoc.Payment.Data;
using LandaDoc.Shared.Contact;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Services;

// Starting a payment of a booking through Makuta (mobile money prompt or card page), shared by the
// patient's own Pay (PaymentsController) and by someone else paying through a payment link
// (PaymentLinksController). Also the checks that a booking can still be paid.
public class MakutaCheckout(PaymentDbContext db, IConfiguration cfg, IPublishEndpoint bus, IMakutaClient makuta, ILogger log)
{
    // Trying again after a failed attempt: the apps send the latest row's id (the Failed one);
    // payments are always made against the booking's Pending row opened at booking
    public async Task<Models.Payment> BookingRowAsync(Models.Payment row) =>
        row.Status == PaymentStatus.Pending
            ? row
            : await db.Payments
                .Where(p => p.AppointmentId == row.AppointmentId && p.Status == PaymentStatus.Pending)
                .OrderBy(p => p.CreatedAt)
                .FirstOrDefaultAsync() ?? row;

    // Why this booking can't be paid now, or null when it can
    public async Task<IActionResult?> RefusalAsync(Models.Payment payment)
    {
        // The ledger's latest row says where the booking stands (the Pending row opened at booking
        // never changes): one already paid, refunded or cancelled can't be paid. A failed attempt
        // can be tried again until the time to pay runs out.
        var latest = await db.Payments
            .Where(p => p.AppointmentId == payment.AppointmentId)
            .OrderByDescending(p => p.CreatedAt)
            .FirstAsync();
        // Released for not being paid in time, or cancelled, before any payment: book again
        if (latest.ProviderRef == CancellationRefunds.CancelledRef(payment.AppointmentId))
            return new ConflictObjectResult(new { error = "This booking was released because it wasn't paid in time, or it was cancelled. Please book again.", code = "booking_closed" });
        if (payment.Status != PaymentStatus.Pending
            || latest.Status is PaymentStatus.Completed or PaymentStatus.Refunded)
            return new ConflictObjectResult(new { error = "Payment is not in a payable state", code = "not_payable" });

        // A claim waiting for the doctor's review already covers this booking
        var claimUnderReview = await db.InsuranceClaims.AnyAsync(c =>
            c.PaymentId == payment.Id && c.Status == InsuranceClaimStatus.Submitted);
        if (claimUnderReview)
            return new ConflictObjectResult(new { error = "An insurance claim for this booking is waiting for the doctor's review", code = "claim_under_review" });
        return null;
    }

    // What's paid online: the whole price, or with cash at the clinic only the deposit (the rest,
    // CashDue, is paid to the doctor in cash). LandaDoc's 1% is always on the whole price.
    private static (decimal Online, decimal LandaDocFee, decimal? CashDue) Amounts(decimal price, bool cashAtClinic)
    {
        var landaDocFee = MobileMoneyFees.LandaDocFee(price);
        if (!cashAtClinic) return (price, landaDocFee, null);
        var deposit = MobileMoneyFees.CashDeposit(price);
        return (deposit, landaDocFee, price - deposit);
    }

    public async Task<IActionResult> MobileMoneyAsync(Models.Payment payment, string? phone, MobileMoneyOperator? op, string? payerName, bool cashAtClinic = false)
    {
        if (string.IsNullOrWhiteSpace(phone) || op is null || string.IsNullOrWhiteSpace(payerName))
            return new BadRequestObjectResult(new { error = "Phone number, operator, and full name are required for mobile money" });
        // Mobile money here is Congolese: the number must be a valid DRC one
        if (!PhoneNumbers.IsDrcNumber(phone))
            return new BadRequestObjectResult(new { error = "Enter a valid Congolese (+243) mobile money number", code = "phone_invalid" });
        var phoneNumber = PhoneNumbers.Normalize(phone, PhoneNumbers.DefaultCountry)!;

        // A fresh reference per attempt (Makuta's thirdPartyReference must be unique); the leading
        // segment is payment.Id in "N" format so an outcome can be traced back to this ledger row
        // without any extra state.
        var reference = $"{payment.Id:N}_{Guid.NewGuid():N}";

        // Fees come on top of the doctor's price (MobileMoneyFees): Makuta is asked for price +
        // LandaDoc's 1%, and adds its own fee to that, so the doctor receives the whole price.
        // Cash at the clinic: "price" here is the deposit.
        var (price, landaDocFee, cashDue) = Amounts(payment.GrossAmount, cashAtClinic);
        var amount = price + landaDocFee;

        var result = await makuta.CollectAsync(reference, amount, phoneNumber, op.Value,
            cashDue is null ? "LandaDoc consultation" : "LandaDoc consultation deposit");
        if (!result.Success)
        {
            log.LogWarning("Makuta refused to start a payment for appointment {AppointmentId}: {Message}",
                payment.AppointmentId, result.Message);
            return new UnprocessableEntityObjectResult(new { error = result.Message ?? "Could not start the mobile money payment" });
        }

        // Remembered so the reconciliation job can ask Makuta about it if no callback comes
        db.MobileMoneyAttempts.Add(new Models.MobileMoneyAttempt
        {
            PaymentId = payment.Id,
            Reference = reference,
            ProviderTransactionId = result.TransactionId,
            Operator = op.Value,
            PhoneNumber = phoneNumber,
            PayerName = payerName.Trim(),
            Amount = price,
            CashDue = cashDue,
            LandaDocFee = landaDocFee,
            FeeMode = result.Fees?.FeeMode,
            Fee = result.Fees?.TotalFee,
            AmountDebited = result.Fees?.AmountDebited,
            AmountCredited = result.Fees?.AmountCredited,
        });
        await db.SaveChangesAsync();

        await HoldBookingWhilePayingAsync(payment);
        log.LogInformation("Mobile money prompt sent for appointment {AppointmentId}: price {Price} (cash at the clinic {CashDue}) + LandaDoc {LandaDocFee} via {Operator} (Makuta {TransactionId}, fee {FeeMode} {Fee}, patient pays {Debited})",
            payment.AppointmentId, price, cashDue, landaDocFee, op, result.TransactionId,
            result.Fees?.FeeMode, result.Fees?.TotalFee, result.Fees?.AmountDebited);
        // LandaDoc must receive price + its fee, Makuta's fee coming on top ("ADD"). The prompt is
        // already on the patient's phone, so this can only be flagged.
        if (result.Fees is { } fees && !fees.FullAmountCredited(amount))
            log.LogWarning("Makuta took its fee out of the amount for appointment {AppointmentId}: mode {FeeMode}, credited {Credited} of {Amount}. Ask Makuta to switch LandaDoc's account to fee mode ADD.",
                payment.AppointmentId, fees.FeeMode, fees.AmountCredited, amount);

        // What the patient approves on the phone: price + LandaDoc's fee + Makuta's fee (Makuta's
        // own figures when it gave them, else the expected 3%)
        var makutaFee = result.Fees is { IsAdded: true, TotalFee: { } f } ? f : ExpectedMakutaFee(amount);
        var total = result.Fees is { IsAdded: true, AmountDebited: { } debited } ? debited : amount + makutaFee;
        // Some operators confirm on a Makuta page rather than by a prompt on the phone
        return new OkObjectResult(new InitiatePaymentResponse(
            PaymentProvider.Makuta, result.RedirectUrl, "Check your phone to approve the payment.",
            price, makutaFee, total, landaDocFee, cashDue));
    }

    // Makuta's expected fee (3%) on what it's asked to collect, when it didn't give its own figure
    private static decimal ExpectedMakutaFee(decimal amount) =>
        Math.Round(amount * MobileMoneyFees.MakutaPercent / 100m, 2, MidpointRounding.AwayFromZero);

    // Card (Visa / Mastercard) through Makuta: Makuta answers with the url of its card page, where
    // the payer types the card in; the outcome comes back like mobile money's (callback, or
    // reconciliation). Same fees on top of the price as mobile money. Makuta wants the payer's
    // phone number (not the card's) and email. country: how to read a number typed without its +
    // code (the payer's country; Congolese when unknown).
    public async Task<IActionResult> CardAsync(Models.Payment payment, string? phone, string? payerName, string? country, string email, bool cashAtClinic = false)
    {
        if (string.IsNullOrWhiteSpace(phone) || string.IsNullOrWhiteSpace(payerName))
            return new BadRequestObjectResult(new { error = "Phone number and full name are required to pay by card" });
        // Card is open to payers abroad too: any valid number, read in the payer's country unless
        // typed with its + code
        var phoneNumber = PhoneNumbers.Normalize(phone, string.IsNullOrWhiteSpace(country) ? PhoneNumbers.DefaultCountry : country);
        if (phoneNumber is null)
            return new BadRequestObjectResult(new { error = "Enter a valid phone number (with its + country code if it isn't Congolese)", code = "phone_invalid" });

        var reference = $"{payment.Id:N}_{Guid.NewGuid():N}";
        var (price, landaDocFee, cashDue) = Amounts(payment.GrossAmount, cashAtClinic);
        var amount = price + landaDocFee;

        var result = await makuta.CollectByCardAsync(reference, amount, phoneNumber, email,
            cashDue is null ? "LandaDoc consultation" : "LandaDoc consultation deposit");
        if (!result.Success || string.IsNullOrWhiteSpace(result.RedirectUrl))
        {
            log.LogWarning("Makuta refused to start a card payment for appointment {AppointmentId}: {Message} (card page {Url})",
                payment.AppointmentId, result.Message, result.RedirectUrl);
            return new UnprocessableEntityObjectResult(new { error = result.Success ? "Makuta didn't give a card payment page" : result.Message ?? "Could not start the card payment" });
        }

        // Operator null = card; remembered for the callback and reconciliation like a prompt
        db.MobileMoneyAttempts.Add(new Models.MobileMoneyAttempt
        {
            PaymentId = payment.Id,
            Reference = reference,
            ProviderTransactionId = result.TransactionId,
            Operator = null,
            PhoneNumber = phoneNumber,
            PayerName = payerName.Trim(),
            PayerEmail = email,   // needed again to refund the card
            Amount = price,
            CashDue = cashDue,
            LandaDocFee = landaDocFee,
            FeeMode = result.Fees?.FeeMode,
            Fee = result.Fees?.TotalFee,
            AmountDebited = result.Fees?.AmountDebited,
            AmountCredited = result.Fees?.AmountCredited,
        });
        await db.SaveChangesAsync();

        await HoldBookingWhilePayingAsync(payment);
        log.LogInformation("Card payment page opened for appointment {AppointmentId}: price {Price} (cash at the clinic {CashDue}) + LandaDoc {LandaDocFee} (Makuta {TransactionId}, fee {FeeMode} {Fee}, patient pays {Debited})",
            payment.AppointmentId, price, cashDue, landaDocFee, result.TransactionId, result.Fees?.FeeMode, result.Fees?.TotalFee, result.Fees?.AmountDebited);
        if (result.Fees is { } fees && !fees.FullAmountCredited(amount))
            log.LogWarning("Makuta took its fee out of the amount for card payment of appointment {AppointmentId}: mode {FeeMode}, credited {Credited} of {Amount}",
                payment.AppointmentId, fees.FeeMode, fees.AmountCredited, amount);

        var makutaFee = result.Fees is { IsAdded: true, TotalFee: { } f } ? f : ExpectedMakutaFee(amount);
        var total = result.Fees is { IsAdded: true, AmountDebited: { } debited } ? debited : amount + makutaFee;
        return new OkObjectResult(new InitiatePaymentResponse(
            PaymentProvider.MakutaCard, result.RedirectUrl, "Complete the card payment on Makuta's page.",
            price, makutaFee, total, landaDocFee, cashDue));
    }

    // The payer is confirming on the phone or the card page: Appointment keeps the booking for
    // Makuta:PaymentHoldMinutes more (default 10) so it isn't released meanwhile
    private Task HoldBookingWhilePayingAsync(Models.Payment payment) =>
        bus.Publish(new PaymentStartedEvent(payment.AppointmentId,
            DateTime.UtcNow.AddMinutes(cfg.GetValue("Makuta:PaymentHoldMinutes", 10)), DateTime.UtcNow));
}
