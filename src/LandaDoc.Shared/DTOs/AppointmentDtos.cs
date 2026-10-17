using System.ComponentModel.DataAnnotations;
using LandaDoc.Shared.Models;
namespace LandaDoc.Shared.DTOs;

public record AppointmentDto(
Guid Id, int RefNumber,
Guid DoctorId, Guid PatientId, Guid? ClinicId,
DateTime SlotStart, DateTime SlotEnd,
string? Motif, AppointmentStatus Status, string? Notes,
string? DoctorName, string? Specialty,
string? PatientName, string? ClinicName,
DateTime CreatedAt,
// While an insurance claim waits for the doctor: when it's declined automatically if they
// haven't answered (real UTC, unlike the slot times)
DateTime? InsuranceReviewDueAt = null,
// The family member who booked it for the patient; null when the patient booked it themselves
Guid? BookedByUserId = null,
// Set when the patient or the doctor cancelled it (not when it expired unpaid): who, when (UTC),
// their reason, and the share of the payment refunded under CancellationPolicy
CancelledBy? CancelledBy = null,
DateTime? CancelledAt = null,
string? CancellationReason = null,
int? RefundPercent = null);
// What cancelling now would mean, shown before the user confirms. CanCancel is false (with
// Reason "too_late" or "invalid_status") when it can't be cancelled any more.
public record CancellationPreviewDto(bool CanCancel, string? Reason, CancelledBy CancelledBy, int RefundPercent, bool IsPaid);
public record CancelAppointmentRequest([StringLength(300)] string? Reason);
public record CreateAppointmentRequest(
[Required] Guid DoctorId,
[Required] DateTime SlotStart,
string? Motif,
Guid? BookForPatientId, // null => booking for self; otherwise a family member/dependent the caller is authorized for
// The establishment the patient chose among those the doctor works at (null: not chosen, e.g. an older app)
Guid? ClinicId = null);
public record UpdateStatusRequest([Required] string Status);
public record RescheduleRequest([Required] DateTime SlotStart);
public record DoctorAppointmentCountDto(Guid DoctorId, int Count);
public record AppointmentStatsDto(int TotalCount, List<DoctorAppointmentCountDto> ByDoctor);