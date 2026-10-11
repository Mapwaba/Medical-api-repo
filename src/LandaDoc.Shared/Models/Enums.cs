namespace LandaDoc.Shared.Models;

// Assistant: works for one doctor (their appointments, schedule and payments) — see DoctorAssistants
public enum UserRole { Patient, Doctor, Admin, Assistant }
public enum AppointmentStatus { Pending, Confirmed, Completed, Cancelled, Rescheduled }
public enum PaymentStatus { Pending, Completed, Refunded, Failed }
public enum PaymentProvider { Stripe, MokoAfrika, Insurance }
// Submitted → (doctor) Approved or Declined, or Expired when the doctor didn't answer before the
// review deadline; Approved → (insurer, recorded by the doctor) Settled or Rejected
public enum InsuranceClaimStatus { Submitted, Approved, Declined, Settled, Rejected, Expired }
public enum MobileMoneyOperator { Airtel, Orange, Mpesa, Africell }
// How LandaDoc sends a doctor their earnings
public enum PayoutMethod { MobileMoney, Bank }
public enum DayOfWeekEnum { Monday, Tuesday, Wednesday, Thursday, Friday, Saturday, Sunday }
public enum Gender { Male, Female, Other }
public enum ClinicType { PrivatePractice, Clinic, Hospital, Lab }
public enum DoctorApprovalStatus { Pending, Approved, Suspended, Rejected }
public enum FamilyRelationType { Parent, Sibling }
public enum FamilyLinkStatus { Pending, Accepted, Declined, Revoked }