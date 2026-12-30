using System.ComponentModel.DataAnnotations;
using LandaDoc.Shared.Models;

namespace LandaDoc.Shared.DTOs;

public record PaymentDto(
    Guid Id, Guid AppointmentId, Guid DoctorId, Guid PatientId,
    decimal GrossAmount, decimal PlatformFee, decimal NetAmount,
    PaymentStatus Status, PaymentProvider? Provider, string? ProviderRef, DateTime CreatedAt,
    // Mobile money only, on the report lists (patient and admin): the operator the patient paid with
    MobileMoneyOperator? Operator = null,
    // Cash at the clinic: what the patient still pays the doctor in cash (the online payment was
    // the deposit). Null for a booking paid in full online.
    decimal? CashDue = null,
    // Cash at the clinic: the code the patient gives the doctor when paying the cash (only ever
    // sent to the patient or whoever booked), and when the doctor recorded the cash as received
    string? CashCode = null,
    DateTime? CashCollectedAt = null
);

// ── Cash at the clinic (decided 2026-12-23) ─────────────────────────
// Whether a doctor takes cash at the clinic (every doctor does until they switch it off), and the
// share paid online as a deposit
public record CashOptionDto(bool AcceptsCash, decimal DepositPercent);

// The doctor switches cash at the clinic on or off
public record SaveCashOptionRequest(bool AcceptsCash);

// The doctor (or assistant) records the cash as received with the patient's code
public record RecordCashRequest([Required, StringLength(12)] string Code);

// PhoneNumber/Operator/PatientFullName are for PaymentProvider.Makuta (mobile money) only. The
// payer's name isn't sent to Makuta: it's kept with the prompt so an admin sending a refund by
// hand knows whom it's for (Payment has no read-model of patient profiles).
// InsurerId/MemberNumber/MemberName are for PaymentProvider.Insurance only (MemberName is the
// main member when the patient is covered as a dependant). Optional so older clients still bind.
// CashAtClinic (Makuta / MakutaCard only): pay only the deposit (MobileMoneyFees.CashDepositPercent)
// now and the rest in cash to the doctor.
public record InitiatePaymentRequest(
    PaymentProvider Provider, string? PhoneNumber, MobileMoneyOperator? Operator, string? PatientFullName,
    Guid? InsurerId = null, string? MemberNumber = null, string? MemberName = null, bool CashAtClinic = false);

// Mobile money (MobileMoneyFees): Price is the doctor's consultation fee, which the doctor
// receives in full; LandaDocFee (1%) and Fee (Makuta's, about 3%) are added on top, and Total is
// what the patient approves on the phone. With cash at the clinic, Price is the deposit and
// CashDue what's left to pay the doctor in cash.
public record InitiatePaymentResponse(PaymentProvider Provider, string? CheckoutUrl, string? Message,
    decimal? Price = null, decimal? Fee = null, decimal? Total = null, decimal? LandaDocFee = null, decimal? CashDue = null);

// ── Payment links: someone else pays (decided 2026-11-27) ───────────
// The patient (or whoever booked) makes a link for an unpaid booking and sends it to a relative,
// who pays on a public page without a LandaDoc account, by card or mobile money. The link works
// 24 hours from when it's made (never past the appointment) and keeps the booking that long.

// PaymentId: the booking's ledger row shown to the patient (Pending, or the last Failed attempt).
// PatientName: whom the appointment is for, shown shortened on the public page ("Ruth M.").
public record CreatePaymentLinkRequest(Guid PaymentId, [StringLength(120)] string? PatientName = null);

// What the patient sees and shares. Url is the public page on the Patient website.
public record PaymentLinkDto(string Token, string Url, Guid AppointmentId, DateTime CreatedAt, DateTime ExpiresAt);

// Where a payment link stands, for the public page
public enum PaymentLinkState
{
    Payable,   // can be paid now
    Paid,      // done: nothing more to pay
    Expired,   // its 24 hours ran out
    Closed,    // the booking was cancelled or released, or an insurance claim covers it
}

// What the public page shows the payer (the doctor's name and place come from Search by their
// ids). PatientName is shortened ("Ruth M."). SlotStart is on the doctor's clock, like every
// appointment time. LatestAt changes whenever the ledger gets a new row (paid or failed attempt),
// so the page can wait for the outcome of a prompt it sent.
public record PublicPaymentLinkDto(
    PaymentLinkState State, Guid DoctorId, Guid? ClinicId, string? PatientName,
    DateTime? SlotStart, decimal Price, DateTime ExpiresAt, PaymentStatus LatestStatus, DateTime LatestAt,
    // The doctor takes cash at the clinic: the payer may pay only the deposit
    bool CashAccepted = false);

// Paying through a link: Makuta (mobile money, Congolese number + operator) or MakutaCard (any
// valid number, with its + code if it isn't Congolese, and an email, which Makuta needs for cards)
public record PayByLinkRequest(
    PaymentProvider Provider,
    [Required, StringLength(120)] string PayerName,
    [Required, StringLength(30)] string PhoneNumber,
    MobileMoneyOperator? Operator = null,
    [StringLength(200)] string? Email = null,
    // Pay only the deposit; the patient pays the rest in cash at the clinic
    bool CashAtClinic = false);

// ── Insurance / medical aid partners ────────────────────────────────

public record InsurerDto(Guid Id, string Name, string? Phone, string? Email, bool IsActive);

// What deleting an insurer did: Deleted, or (when claims were made with it) SwitchedOff — it's
// kept for those claims but no longer offered to patients
public record DeleteInsurerResult(bool Deleted, bool SwitchedOff, int Claims);

public record SaveInsurerRequest([Required, StringLength(120)] string Name, string? Phone, string? Email, bool IsActive = true);

public record InsuranceClaimDto(
    Guid Id, Guid PaymentId, Guid AppointmentId, Guid DoctorId, Guid PatientId,
    Guid InsurerId, string InsurerName, string MemberNumber, string? MemberName,
    decimal Amount, InsuranceClaimStatus Status,
    string? Note, string? InsurerReference,
    DateTime CreatedAt, DateTime UpdatedAt,
    // What the insurer gave the doctor when they confirmed the cover (authorisation number,
    // or the name of the agent they spoke to); set when the claim is approved
    string? AuthorizationReference = null
);

// The insurers a doctor takes. AcceptsAll = every active partner, including ones added later
// (the default for a doctor who never chose); otherwise only InsurerIds (empty = none).
public record AcceptedInsurersDto(bool AcceptsAll, List<Guid> InsurerIds);

// Note is the reason on decline/reject, and the insurer's payment reference on settle.
public record ClaimActionRequest(string? Note);

// ── Doctor payouts ──────────────────────────────────────────────────
// LandaDoc collects card and mobile money payments, then pays each doctor their share. An admin
// sends the money (outside the app) and records it here; the doctor sees their balance and history.

// Where the doctor wants to be paid. Changing it clears IsVerified until an admin checks it again.
public record PayoutAccountDto(
    Guid DoctorId, PayoutMethod Method, string AccountName,
    MobileMoneyOperator? Operator, string? MobileNumber,
    string? BankName, string? BankAccountNumber,
    bool IsVerified, DateTime? VerifiedAt, DateTime UpdatedAt);

public record SavePayoutAccountRequest(
    PayoutMethod Method,
    [Required, StringLength(120)] string AccountName,
    MobileMoneyOperator? Operator,
    [StringLength(30)] string? MobileNumber,
    [StringLength(120)] string? BankName,
    [StringLength(60)] string? BankAccountNumber);

// What LandaDoc owes a doctor: their share of card and mobile money payments, minus LandaDoc's
// fee on insurance claims the insurer paid them directly, minus what was already paid out.
// Balance can be negative when insurance fees exceed new earnings.
public record DoctorBalanceDto(
    Guid DoctorId, decimal Earned, decimal InsuranceFees, decimal PaidOut, decimal Balance,
    DateTime? LastPayoutAt, PayoutAccountDto? Account);

public record PayoutDto(Guid Id, Guid DoctorId, decimal Amount, string PaidTo, string? Reference, string? Note, DateTime PaidAt);

public record DoctorPayoutsDto(DoctorBalanceDto Balance, List<PayoutDto> Payouts);

public record RecordPayoutRequest(
    [Range(0.01, 1_000_000)] decimal Amount,
    [StringLength(100)] string? Reference,
    [StringLength(300)] string? Note);

// ── Cancellation refunds ────────────────────────────────────────────
// Money going back to a patient after a cancellation (see CancellationPolicy). Card refunds go
// through Stripe and mobile money ones through Makuta automatically; when that can't be done
// the refund waits as ToSendByHand for an admin to send and mark as sent.
public record RefundDto(
    Guid Id, Guid AppointmentId, Guid DoctorId, Guid PatientId,
    decimal Amount, decimal PaidAmount, int Percent, PaymentProvider Provider, RefundStatus Status,
    string? PhoneNumber, MobileMoneyOperator? Operator, string? PayerName,
    string? ProviderRef, string? Note, DateTime CreatedAt, DateTime? CompletedAt);

public record MarkRefundSentRequest(
    [StringLength(100)] string? Reference,
    [StringLength(300)] string? Note);


// The numbers next to the menus. A doctor (or their assistant): claims still to review (declined
// automatically if not answered in time) and approved claims the insurer hasn't paid yet. A
// patient: their claims (or those they filed for family) still waiting for the doctor's answer.
public record InsuranceClaimCountsDto(int ToReview, int AwaitingInsurer, int Waiting);
