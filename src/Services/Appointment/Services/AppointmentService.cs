using LandaDoc.Appointment.Data;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using LandaDoc.Shared.Security;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Appointment.Services;

public class AppointmentService(AppointmentDbContext db, IPublishEndpoint bus, IConfiguration cfg) : IAppointmentService
{
    // Slot times are on the doctor's clock, whose zone this service doesn't know (Availability
    // does, and hides started slots). As a backstop, a slot that has already started on the
    // earliest clock doctors use (Booking:TimeZone, Kinshasa by default — Lubumbashi is an hour
    // ahead) is refused: it has started everywhere, and no future slot is ever refused.
    private bool HasStarted(DateTime slotStart) =>
        slotStart <= LocalClock.Now(cfg["Booking:TimeZone"] ?? LocalClock.DefaultTimeZone);

    public async Task<CreateAppointmentResult> CreateAsync(Guid callerId, CreateAppointmentRequest req)
    {
        // BookForPatientId is a target, never trusted directly: the caller's own identity
        // still comes exclusively from the JWT. When booking for someone else, the target
        // must be backed by a server-side authorization record populated only from
        // Identity-originated family-link/dependent events — never from client input.
        var targetPatientId = req.BookForPatientId ?? callerId;
        string? targetFirstName = null;
        if (targetPatientId != callerId)
        {
            var authorization = await db.BookingAuthorizations.FirstOrDefaultAsync(a =>
                a.BookerId == callerId && a.TargetId == targetPatientId);
            if (authorization is null)
                return new CreateAppointmentResult(CreateAppointmentResultStatus.Forbidden);
            targetFirstName = authorization.TargetFirstName;
        }

        if (HasStarted(req.SlotStart))
            return new CreateAppointmentResult(CreateAppointmentResultStatus.SlotInPast);

        // Conflict check — no two active bookings at the same slot
        var conflict = await db.Appointments.AnyAsync(a =>
            a.DoctorId == req.DoctorId &&
            a.SlotStart == req.SlotStart &&
            a.Status != AppointmentStatus.Cancelled);
        if (conflict)
            return new CreateAppointmentResult(CreateAppointmentResultStatus.SlotConflict);

        var appt = new Models.Appointment
        {
            DoctorId = req.DoctorId,
            PatientId = targetPatientId,
            BookedByUserId = callerId,
            ClinicId = req.ClinicId,
            SlotStart = req.SlotStart,
            SlotEnd = req.SlotStart.AddMinutes(30),
            Motif = req.Motif,
            Status = AppointmentStatus.Pending
        };
        db.Appointments.Add(appt);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (AppointmentDbContext.IsSlotTaken(ex))
        {
            // Booked by someone else between the check above and this save
            return new CreateAppointmentResult(CreateAppointmentResultStatus.SlotConflict);
        }

        // Publish domain event AFTER the DB commit
        await bus.Publish(new BookingCreatedEvent(
            AppointmentId: appt.Id,
            DoctorId: appt.DoctorId,
            PatientId: appt.PatientId,
            ClinicId: appt.ClinicId,
            SlotStart: appt.SlotStart,
            ConsultationFee: null, // enriched by Payment service from its own data
            PlatformFeePct: null,
            PatientEmail: null, // Notification service looks this up
            PatientPhone: null, // Notification service looks this up
            DoctorName: null,
            PatientName: targetFirstName,   // only when booked for a relative: their messages say who it's for
            OccurredAt: DateTime.UtcNow,
            BookedByUserId: appt.BookedByUserId
        ));

        return new CreateAppointmentResult(CreateAppointmentResultStatus.Success, appt);
    }

    public Task<Models.Appointment?> GetByIdAsync(Guid id) =>
        db.Appointments.FirstOrDefaultAsync(a => a.Id == id);

    // A patient's own appointments plus those they booked for a family member
    public Task<List<Models.Appointment>> GetMineAsync(Guid callerId, string role) =>
        db.Appointments
            .Where(a => role == "Doctor" ? a.DoctorId == callerId : a.PatientId == callerId || a.BookedByUserId == callerId)
            .OrderByDescending(a => a.SlotStart)
            .ToListAsync();

    public Task<List<Models.Appointment>> GetAllAsync(DateTime? from, DateTime? to)
    {
        // Slots hold the clinic's clock time, stored as UTC: compare the dates the same way
        DateTime? start = from is { } f ? DateTime.SpecifyKind(f, DateTimeKind.Utc) : null;
        DateTime? end = to is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null;
        return db.Appointments
            .Where(a => (start == null || a.SlotStart >= start) && (end == null || a.SlotStart < end))
            .OrderByDescending(a => a.SlotStart)
            .ToListAsync();
    }

    public async Task<CompleteAppointmentResult> CompleteAsync(Guid appointmentId, Guid doctorId)
    {
        var appt = await db.Appointments.FirstOrDefaultAsync(a => a.Id == appointmentId);
        if (appt is null) return new CompleteAppointmentResult(CompleteAppointmentResultStatus.NotFound);
        if (appt.DoctorId != doctorId) return new CompleteAppointmentResult(CompleteAppointmentResultStatus.Forbidden);
        if (appt.Status is not (AppointmentStatus.Pending or AppointmentStatus.Confirmed))
            return new CompleteAppointmentResult(CompleteAppointmentResultStatus.InvalidStatus);

        appt.Status = AppointmentStatus.Completed;
        appt.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        // Publish domain event AFTER the DB commit
        await bus.Publish(new AppointmentCompletedEvent(
            AppointmentId: appt.Id,
            DoctorId: appt.DoctorId,
            PatientId: appt.PatientId,
            CompletedAt: appt.UpdatedAt,
            OccurredAt: DateTime.UtcNow
        ));

        return new CompleteAppointmentResult(CompleteAppointmentResultStatus.Success, appt);
    }

    // The patient didn't come: only a confirmed (paid) appointment, once its start time has passed.
    // Nothing is refunded: the payment or cash deposit stays with the doctor.
    public async Task<NoShowResult> MarkNoShowAsync(Guid appointmentId, Guid doctorId, IReadOnlyList<Guid>? clinics)
    {
        var appt = await db.Appointments.FirstOrDefaultAsync(a => a.Id == appointmentId);
        if (appt is null) return new NoShowResult(NoShowResultStatus.NotFound);
        if (appt.DoctorId != doctorId || !DoctorAssistants.CanSee(clinics, appt.ClinicId))
            return new NoShowResult(NoShowResultStatus.Forbidden);
        if (appt.Status != AppointmentStatus.Confirmed) return new NoShowResult(NoShowResultStatus.InvalidStatus);
        if (!HasStarted(appt.SlotStart)) return new NoShowResult(NoShowResultStatus.TooEarly);

        appt.Status = AppointmentStatus.NoShow;
        appt.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        await bus.Publish(new AppointmentNoShowEvent(appt.Id, appt.DoctorId, appt.PatientId, appt.SlotStart, DateTime.UtcNow));
        return new NoShowResult(NoShowResultStatus.Success, appt);
    }

    public async Task<RescheduleAppointmentResult> RescheduleAsync(Guid appointmentId, Guid patientId, RescheduleRequest req)
    {
        var appt = await db.Appointments.FirstOrDefaultAsync(a => a.Id == appointmentId);
        if (appt is null) return new RescheduleAppointmentResult(RescheduleAppointmentResultStatus.NotFound);
        // The patient, or the family member who booked it for them
        if (appt.PatientId != patientId && appt.BookedByUserId != patientId)
            return new RescheduleAppointmentResult(RescheduleAppointmentResultStatus.Forbidden);
        if (appt.Status is not (AppointmentStatus.Pending or AppointmentStatus.Confirmed))
            return new RescheduleAppointmentResult(RescheduleAppointmentResultStatus.InvalidStatus);
        if (HasStarted(req.SlotStart))
            return new RescheduleAppointmentResult(RescheduleAppointmentResultStatus.SlotInPast);

        var conflict = await db.Appointments.AnyAsync(a =>
            a.Id != appointmentId &&
            a.DoctorId == appt.DoctorId &&
            a.SlotStart == req.SlotStart &&
            a.Status != AppointmentStatus.Cancelled);
        if (conflict)
            return new RescheduleAppointmentResult(RescheduleAppointmentResultStatus.SlotConflict);

        var oldSlotStart = appt.SlotStart;
        appt.SlotStart = req.SlotStart;
        appt.SlotEnd = req.SlotStart.AddMinutes(30);
        appt.UpdatedAt = DateTime.UtcNow;
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (AppointmentDbContext.IsSlotTaken(ex))
        {
            // Booked by someone else between the check above and this save
            return new RescheduleAppointmentResult(RescheduleAppointmentResultStatus.SlotConflict);
        }

        // Publish domain event AFTER the DB commit
        await bus.Publish(new AppointmentRescheduledEvent(
            AppointmentId: appt.Id,
            DoctorId: appt.DoctorId,
            PatientId: appt.PatientId,
            OldSlotStart: oldSlotStart,
            NewSlotStart: appt.SlotStart,
            OccurredAt: DateTime.UtcNow
        ));

        return new RescheduleAppointmentResult(RescheduleAppointmentResultStatus.Success, appt);
    }

    // ── Cancelling ─────────────────────────────────────────────────────
    // The patient (or the family member who booked) can cancel until the visit starts; the doctor
    // can cancel any appointment not yet completed. The refund follows CancellationPolicy, read on
    // the same clock as the slots (Booking:TimeZone; for doctors an hour ahead in Lubumbashi this
    // gives the patient up to an hour more, never less). Payment refunds what was paid.

    // null: no such appointment, or not the caller's
    public async Task<CancellationPreviewDto?> PreviewCancellationAsync(Guid appointmentId, Guid callerId, bool asDoctor)
    {
        var appt = await db.Appointments.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appointmentId);
        if (appt is null || !MayCancel(appt, callerId, asDoctor)) return null;
        var by = asDoctor ? CancelledBy.Doctor : CancelledBy.Patient;
        var refusal = Refusal(appt, by);
        return new CancellationPreviewDto(refusal is null, refusal switch
        {
            CancelAppointmentResultStatus.TooLate => "too_late",
            CancelAppointmentResultStatus.InvalidStatus => "invalid_status",
            _ => null
        }, by, CancellationPolicy.RefundPercent(by, appt.SlotStart, ClockNow()), appt.Status == AppointmentStatus.Confirmed);
    }

    public async Task<CancelAppointmentResult> CancelAsync(Guid appointmentId, Guid callerId, bool asDoctor, string? reason)
    {
        var appt = await db.Appointments.FirstOrDefaultAsync(a => a.Id == appointmentId);
        if (appt is null) return new CancelAppointmentResult(CancelAppointmentResultStatus.NotFound);
        if (!MayCancel(appt, callerId, asDoctor)) return new CancelAppointmentResult(CancelAppointmentResultStatus.Forbidden);
        var by = asDoctor ? CancelledBy.Doctor : CancelledBy.Patient;
        if (Refusal(appt, by) is { } refused) return new CancelAppointmentResult(refused);

        var wasPaid = appt.Status == AppointmentStatus.Confirmed;
        var percent = CancellationPolicy.RefundPercent(by, appt.SlotStart, ClockNow());
        appt.Status = AppointmentStatus.Cancelled;
        appt.CancelledBy = by;
        appt.CancelledAt = DateTime.UtcNow;
        appt.CancellationReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        appt.RefundPercent = wasPaid ? percent : null;
        // A claim waiting for the doctor no longer needs reviewing
        appt.AwaitingInsuranceReview = false;
        appt.InsuranceReviewRemindAt = null;
        appt.InsuranceReviewDueAt = null;
        appt.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        // Publish domain event AFTER the DB commit: Payment refunds, Availability frees the slot,
        // Notification tells both sides
        await bus.Publish(new AppointmentCancelledEvent(
            appt.Id, appt.DoctorId, appt.PatientId, by, percent, wasPaid, appt.SlotStart, appt.CancellationReason, DateTime.UtcNow));

        return new CancelAppointmentResult(CancelAppointmentResultStatus.Success, appt);
    }

    private static bool MayCancel(Models.Appointment appt, Guid callerId, bool asDoctor) =>
        asDoctor ? appt.DoctorId == callerId : appt.PatientId == callerId || appt.BookedByUserId == callerId;

    private CancelAppointmentResultStatus? Refusal(Models.Appointment appt, CancelledBy by) =>
        appt.Status is not (AppointmentStatus.Pending or AppointmentStatus.Confirmed) ? CancelAppointmentResultStatus.InvalidStatus
        : by == CancelledBy.Patient && HasStarted(appt.SlotStart) ? CancelAppointmentResultStatus.TooLate
        : null;

    private DateTime ClockNow() => LocalClock.Now(cfg["Booking:TimeZone"] ?? LocalClock.DefaultTimeZone);

    public async Task<AppointmentStatsDto> GetStatsByDoctorAsync()
    {
        var grouped = await db.Appointments
            .GroupBy(a => a.DoctorId)
            .Select(g => new { DoctorId = g.Key, Count = g.Count() })
            .OrderByDescending(g => g.Count)
            .ToListAsync();

        var byDoctor = grouped.Select(g => new DoctorAppointmentCountDto(g.DoctorId, g.Count)).ToList();
        return new AppointmentStatsDto(byDoctor.Sum(d => d.Count), byDoctor);
    }
}
