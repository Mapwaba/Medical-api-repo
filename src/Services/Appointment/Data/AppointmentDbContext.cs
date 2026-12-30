using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Appointment.Data;

public class AppointmentDbContext(DbContextOptions<AppointmentDbContext> options)
    : DbContext(options)
{
    public DbSet<Models.Appointment> Appointments => Set<Models.Appointment>();
    public DbSet<Models.BookingAuthorization> BookingAuthorizations => Set<Models.BookingAuthorization>();

    public const string ActiveSlotIndex = "ux_appointments_active_slot";

    // The save failed because another active booking already holds this doctor's slot
    public static bool IsSlotTaken(DbUpdateException ex) =>
        ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation } pg
        && pg.ConstraintName == ActiveSlotIndex;

    protected override void OnModelCreating(ModelBuilder mb)
    {
        // ── Appointment ──────────────────────────────────────────────────
        mb.Entity<Models.Appointment>(e =>
        {
            e.ToTable("appointments");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.RefNumber).HasColumnName("ref_number")
                .ValueGeneratedOnAdd();
            e.Property(x => x.DoctorId).HasColumnName("doctor_id");
            e.Property(x => x.PatientId).HasColumnName("patient_id");
            e.Property(x => x.BookedByUserId).HasColumnName("booked_by_user_id");
            e.Property(x => x.ClinicId).HasColumnName("clinic_id");
            e.Property(x => x.SlotStart).HasColumnName("slot_start");
            e.Property(x => x.SlotEnd).HasColumnName("slot_end");
            e.Property(x => x.Motif).HasColumnName("motif");
            e.Property(x => x.Status).HasColumnName("status")
                .HasConversion<string>();
            e.Property(x => x.Notes).HasColumnName("notes");
            e.Property(x => x.AwaitingInsuranceReview).HasColumnName("awaiting_insurance_review");
            e.Property(x => x.InsuranceReviewRemindAt).HasColumnName("insurance_review_remind_at");
            e.Property(x => x.InsuranceReviewDueAt).HasColumnName("insurance_review_due_at");
            e.Property(x => x.PaymentDueAt).HasColumnName("payment_due_at");
            e.Property(x => x.CancelledBy).HasColumnName("cancelled_by").HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.CancelledAt).HasColumnName("cancelled_at");
            e.Property(x => x.CancellationReason).HasColumnName("cancellation_reason").HasMaxLength(300);
            e.Property(x => x.RefundPercent).HasColumnName("refund_percent");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");

            // One active booking per doctor and slot, enforced by PostgreSQL: the conflict check in
            // AppointmentService gives the usual answer, and this catches two requests for the same
            // slot that both pass the check at the same moment. Cancelled bookings (including
            // expired unpaid ones) don't count, so their slot can be booked again. Also serves as
            // the lookup index for that check.
            e.HasIndex(x => new { x.DoctorId, x.SlotStart })
                .HasDatabaseName(ActiveSlotIndex)
                .IsUnique()
                .HasFilter("status <> 'Cancelled'");
        });

        // ── BookingAuthorization ─────────────────────────────────────────
        mb.Entity<Models.BookingAuthorization>(e =>
        {
            e.ToTable("booking_authorizations");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.BookerId).HasColumnName("booker_id");
            e.Property(x => x.TargetId).HasColumnName("target_id");
            e.Property(x => x.IsDependentTarget).HasColumnName("is_dependent_target");
            e.Property(x => x.TargetFirstName).HasColumnName("target_first_name").HasMaxLength(100);
            e.Property(x => x.SourceId).HasColumnName("source_id");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            // MassTransit is at-least-once — a redelivered event must not duplicate rows
            e.HasIndex(x => new { x.BookerId, x.TargetId }).IsUnique();
            e.HasIndex(x => x.SourceId);
        });
    }
}
