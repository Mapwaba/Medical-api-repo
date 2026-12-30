namespace LandaDoc.Shared.Models;

// Assistant: works for one doctor (their appointments, schedule and payments) — see DoctorAssistants
public enum UserRole { Patient, Doctor, Admin, Assistant }
// NoShow: the patient didn't come; the doctor (or assistant) marked it after the start time.
// Whatever was paid stays with the doctor (no refund), like a cancellation under 24 hours.
public enum AppointmentStatus { Pending, Confirmed, Completed, Cancelled, Rescheduled, NoShow }
public enum PaymentStatus { Pending, Completed, Refunded, Failed }
// Stripe: card, payers living outside the DRC. Makuta: mobile money. MakutaCard: Visa card through
// Makuta's card page, payers living in the DRC (see PaymentMethods).
public enum PaymentProvider { Stripe, Makuta, Insurance, MakutaCard }
// Submitted → (doctor) Approved or Declined, or Expired when the doctor didn't answer before the
// review deadline; Approved → (insurer, recorded by the doctor) Settled or Rejected. Cancelled:
// the appointment was cancelled before the visit, so the insurer is never billed.
public enum InsuranceClaimStatus { Submitted, Approved, Declined, Settled, Rejected, Expired, Cancelled }
// Who cancelled an appointment (decides the refund, see CancellationPolicy)
public enum CancelledBy { Patient, Doctor }
// A refund owed to a patient after a cancellation: Processing while Stripe or Makuta works on
// it, Completed once the money is on its way back, ToSendByHand when an admin has to send it
// (Makuta refused or couldn't be reached, or the paying number isn't known)
public enum RefundStatus { Processing, Completed, ToSendByHand }
public enum MobileMoneyOperator { Airtel, Orange, Mpesa, Africell }
// How LandaDoc sends a doctor their earnings
public enum PayoutMethod { MobileMoney, Bank }
public enum DayOfWeekEnum { Monday, Tuesday, Wednesday, Thursday, Friday, Saturday, Sunday }
public enum Gender { Male, Female, Other }
public enum ClinicType { PrivatePractice, Clinic, Hospital, Lab }
public enum DoctorApprovalStatus { Pending, Approved, Suspended, Rejected }
public enum FamilyRelationType { Parent, Sibling }
public enum FamilyLinkStatus { Pending, Accepted, Declined, Revoked }