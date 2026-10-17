using System.ComponentModel.DataAnnotations;
using LandaDoc.Shared.Models;

namespace LandaDoc.Shared.DTOs;

public record PaymentDto(
    Guid Id, Guid AppointmentId, Guid DoctorId, Guid PatientId,
    decimal GrossAmount, decimal PlatformFee, decimal NetAmount,
    PaymentStatus Status, PaymentProvider? Provider, string? ProviderRef, DateTime CreatedAt,
    // Mobile money only, on the report lists (patient and admin): the operator the patient paid with
    MobileMoneyOperator? Operator = null
);

// PatientFullName is required only for MokoAfrika — its debit request wants a first/last
// name for the mobile money receipt, and Payment has no local read-model of patient profile
// data (unlike DoctorFee, nothing publishes it). Simplest source is the patient typing it at
// checkout, same as any mobile money form. Email comes from the caller's own JWT claim instead.
// InsurerId/MemberNumber/MemberName are for PaymentProvider.Insurance only (MemberName is the
// main member when the patient is covered as a dependant). Optional so older clients still bind.
public record InitiatePaymentRequest(
    PaymentProvider Provider, string? PhoneNumber, MobileMoneyOperator? Operator, string? PatientFullName,
    Guid? InsurerId = null, string? MemberNumber = null, string? MemberName = null);

public record InitiatePaymentResponse(PaymentProvider Provider, string? CheckoutUrl, string? Message);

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
// through Stripe and mobile money ones through FreshPay automatically; when FreshPay can't do it
// the refund waits as ToSendByHand for an admin to send and mark as sent.
public record RefundDto(
    Guid Id, Guid AppointmentId, Guid DoctorId, Guid PatientId,
    decimal Amount, decimal PaidAmount, int Percent, PaymentProvider Provider, RefundStatus Status,
    string? PhoneNumber, MobileMoneyOperator? Operator, string? PayerName,
    string? ProviderRef, string? Note, DateTime CreatedAt, DateTime? CompletedAt);

public record MarkRefundSentRequest(
    [StringLength(100)] string? Reference,
    [StringLength(300)] string? Note);

// One wallet of LandaDoc's mobile money account at Moko Afrika (FreshPay), per operator and
// currency: "debit" wallets receive what patients pay, "credit" wallets fund payouts (a payout
// fails when its credit wallet is short).
public record MobileMoneyWalletDto(string Operator, string Currency, string WalletType, decimal Amount);

// The numbers next to the menus. A doctor (or their assistant): claims still to review (declined
// automatically if not answered in time) and approved claims the insurer hasn't paid yet. A
// patient: their claims (or those they filed for family) still waiting for the doctor's answer.
public record InsuranceClaimCountsDto(int ToReview, int AwaitingInsurer, int Waiting);
