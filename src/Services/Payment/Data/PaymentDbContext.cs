using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Data;

public class PaymentDbContext(DbContextOptions<PaymentDbContext> options)
    : DbContext(options)
{
    public DbSet<Models.Payment> Payments => Set<Models.Payment>();
    public DbSet<Models.DoctorFee> DoctorFees => Set<Models.DoctorFee>();
    public DbSet<Models.Insurer> Insurers => Set<Models.Insurer>();
    public DbSet<Models.InsuranceClaim> InsuranceClaims => Set<Models.InsuranceClaim>();
    public DbSet<Models.DoctorInsurerChoice> DoctorInsurerChoices => Set<Models.DoctorInsurerChoice>();
    public DbSet<Models.DoctorPayoutAccount> DoctorPayoutAccounts => Set<Models.DoctorPayoutAccount>();
    public DbSet<Models.DoctorPayout> DoctorPayouts => Set<Models.DoctorPayout>();
    public DbSet<Models.MobileMoneyAttempt> MobileMoneyAttempts => Set<Models.MobileMoneyAttempt>();
    public DbSet<Models.Refund> Refunds => Set<Models.Refund>();
    public DbSet<Models.PaymentLink> PaymentLinks => Set<Models.PaymentLink>();
    public DbSet<Models.DoctorCashChoice> DoctorCashChoices => Set<Models.DoctorCashChoice>();
    public DbSet<Models.CashCollection> CashCollections => Set<Models.CashCollection>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        // Doctors who switched cash at the clinic off (no row = takes cash)
        mb.Entity<Models.DoctorCashChoice>(e =>
        {
            e.ToTable("doctor_cash_choices");
            e.HasKey(x => x.DoctorId);
            e.Property(x => x.DoctorId).HasColumnName("doctor_id");
            e.Property(x => x.AcceptsCash).HasColumnName("accepts_cash");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });

        // Cash paid at the clinic, recorded by the doctor with the patient's code (one per appointment)
        mb.Entity<Models.CashCollection>(e =>
        {
            e.ToTable("cash_collections");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.AppointmentId).HasColumnName("appointment_id");
            e.Property(x => x.DoctorId).HasColumnName("doctor_id");
            e.Property(x => x.PatientId).HasColumnName("patient_id");
            e.Property(x => x.Amount).HasColumnName("amount").HasPrecision(10, 2);
            e.Property(x => x.RecordedByUserId).HasColumnName("recorded_by_user_id");
            e.Property(x => x.CollectedAt).HasColumnName("collected_at");
            e.HasIndex(x => x.AppointmentId).IsUnique();
            e.HasIndex(x => x.DoctorId);
        });

        // Links sent to someone else to pay a booking (one per booking, found by their token)
        mb.Entity<Models.PaymentLink>(e =>
        {
            e.ToTable("payment_links");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Token).HasColumnName("token").HasMaxLength(64);
            e.Property(x => x.PaymentId).HasColumnName("payment_id");
            e.Property(x => x.AppointmentId).HasColumnName("appointment_id");
            e.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            e.Property(x => x.DoctorId).HasColumnName("doctor_id");
            e.Property(x => x.ClinicId).HasColumnName("clinic_id");
            e.Property(x => x.PatientName).HasColumnName("patient_name").HasMaxLength(80);
            e.Property(x => x.SlotStart).HasColumnName("slot_start");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.Attempts).HasColumnName("attempts");
            e.HasIndex(x => x.Token).IsUnique();
            e.HasIndex(x => x.AppointmentId).IsUnique();
        });

        // Cancellation refunds, until the money is on its way back (one per appointment)
        mb.Entity<Models.Refund>(e =>
        {
            e.ToTable("refunds");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.AppointmentId).HasColumnName("appointment_id");
            e.Property(x => x.DoctorId).HasColumnName("doctor_id");
            e.Property(x => x.PatientId).HasColumnName("patient_id");
            e.Property(x => x.PaymentRowId).HasColumnName("payment_row_id");
            e.Property(x => x.Amount).HasColumnName("amount").HasPrecision(10, 2);
            e.Property(x => x.PaidAmount).HasColumnName("paid_amount").HasPrecision(10, 2);
            e.Property(x => x.Percent).HasColumnName("percent");
            e.Property(x => x.Provider).HasColumnName("provider").HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.PhoneNumber).HasColumnName("phone_number").HasMaxLength(30);
            e.Property(x => x.Operator).HasColumnName("operator").HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.PayerName).HasColumnName("payer_name").HasMaxLength(120);
            e.Property(x => x.PayerEmail).HasColumnName("payer_email").HasMaxLength(200);
            e.Property(x => x.Reference).HasColumnName("reference").HasMaxLength(100);
            e.Property(x => x.ProviderRef).HasColumnName("provider_ref").HasMaxLength(100);
            e.Property(x => x.Note).HasColumnName("note").HasMaxLength(300);
            e.Property(x => x.CompletedByAdminId).HasColumnName("completed_by_admin_id");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.LastCheckedAt).HasColumnName("last_checked_at");
            e.Property(x => x.CompletedAt).HasColumnName("completed_at");

            // MassTransit redelivers: one refund per appointment
            e.HasIndex(x => x.AppointmentId).IsUnique();
            e.HasIndex(x => x.Reference).IsUnique().HasFilter("reference IS NOT NULL");
            e.HasIndex(x => x.Status);
        });

        // Mobile money prompts sent to Makuta, until their outcome is recorded in the ledger
        mb.Entity<Models.MobileMoneyAttempt>(e =>
        {
            e.ToTable("mobile_money_attempts");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.PaymentId).HasColumnName("payment_id");
            e.Property(x => x.Reference).HasColumnName("reference").HasMaxLength(80);
            e.Property(x => x.ProviderTransactionId).HasColumnName("provider_transaction_id").HasMaxLength(80);
            e.Property(x => x.Operator).HasColumnName("operator").HasConversion<string>();
            e.Ignore(x => x.IsCard);
            e.Property(x => x.PhoneNumber).HasColumnName("phone_number").HasMaxLength(30);
            e.Property(x => x.PayerName).HasColumnName("payer_name").HasMaxLength(120);
            e.Property(x => x.PayerEmail).HasColumnName("payer_email").HasMaxLength(200);
            e.Property(x => x.Amount).HasColumnName("amount").HasPrecision(10, 2);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.LastCheckedAt).HasColumnName("last_checked_at");
            e.Property(x => x.ResolvedAt).HasColumnName("resolved_at");
            e.Property(x => x.Outcome).HasColumnName("outcome").HasMaxLength(40);
            e.Property(x => x.LandaDocFee).HasColumnName("landadoc_fee").HasPrecision(10, 2);
            e.Property(x => x.FeeMode).HasColumnName("fee_mode").HasMaxLength(20);
            e.Property(x => x.Fee).HasColumnName("fee").HasPrecision(10, 2);
            e.Property(x => x.AmountDebited).HasColumnName("amount_debited").HasPrecision(10, 2);
            e.Property(x => x.AmountCredited).HasColumnName("amount_credited").HasPrecision(10, 2);
            e.Property(x => x.CashDue).HasColumnName("cash_due").HasPrecision(10, 2);

            e.HasIndex(x => x.Reference).IsUnique();
            e.HasIndex(x => x.ResolvedAt);   // the reconciliation job reads the unresolved ones
        });

        mb.Entity<Models.Payment>(e =>
        {
            e.ToTable("payments");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.AppointmentId).HasColumnName("appointment_id");
            e.Property(x => x.DoctorId).HasColumnName("doctor_id");
            e.Property(x => x.PatientId).HasColumnName("patient_id");
            e.Property(x => x.BookedByUserId).HasColumnName("booked_by_user_id");
            e.Property(x => x.GrossAmount).HasColumnName("gross_amount").HasPrecision(10, 2);
            e.Property(x => x.PlatformFee).HasColumnName("platform_fee").HasPrecision(10, 2);
            e.Property(x => x.NetAmount).HasColumnName("net_amount").HasPrecision(10, 2);
            e.Property(x => x.Status).HasColumnName("status")
                .HasConversion<string>();
            e.Property(x => x.Provider).HasColumnName("provider")
                .HasConversion<string>();
            e.Property(x => x.ProviderRef).HasColumnName("provider_ref");
            e.Property(x => x.CashDue).HasColumnName("cash_due").HasPrecision(10, 2);
            e.Property(x => x.CashCode).HasColumnName("cash_code").HasMaxLength(12);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            // lets the consumer/webhook check for an existing row before inserting
            e.HasIndex(x => x.AppointmentId);
            e.HasIndex(x => x.ProviderRef).IsUnique().HasFilter("provider_ref IS NOT NULL");
        });

        mb.Entity<Models.DoctorFee>(e =>
        {
            e.ToTable("doctor_fees");
            e.HasKey(x => x.DoctorId);
            e.Property(x => x.DoctorId).HasColumnName("doctor_id");
            e.Property(x => x.ConsultationFee).HasColumnName("consultation_fee").HasPrecision(10, 2);
            e.Property(x => x.PlatformFeePct).HasColumnName("platform_fee_pct").HasPrecision(5, 2);
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });

        // Partner insurers, managed by admins (names are unique)
        mb.Entity<Models.Insurer>(e =>
        {
            e.ToTable("insurers");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(120);
            e.Property(x => x.Phone).HasColumnName("phone");
            e.Property(x => x.Email).HasColumnName("email");
            e.Property(x => x.IsActive).HasColumnName("is_active");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => x.Name).IsUnique();
        });

        // Insurance claims: updated in place as they move through review and reconciliation,
        // looked up by appointment (patient's page) and by doctor (doctor's Payments page)
        mb.Entity<Models.InsuranceClaim>(e =>
        {
            e.ToTable("insurance_claims");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.PaymentId).HasColumnName("payment_id");
            e.Property(x => x.AppointmentId).HasColumnName("appointment_id");
            e.Property(x => x.DoctorId).HasColumnName("doctor_id");
            e.Property(x => x.PatientId).HasColumnName("patient_id");
            e.Property(x => x.InsurerId).HasColumnName("insurer_id");
            e.Property(x => x.InsurerName).HasColumnName("insurer_name");
            e.Property(x => x.MemberNumber).HasColumnName("member_number");
            e.Property(x => x.MemberName).HasColumnName("member_name");
            e.Property(x => x.Amount).HasColumnName("amount").HasPrecision(10, 2);
            e.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            e.Property(x => x.Note).HasColumnName("note");
            e.Property(x => x.InsurerReference).HasColumnName("insurer_reference");
            e.Property(x => x.AuthorizationReference).HasColumnName("authorization_reference");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.HasIndex(x => x.AppointmentId);
            e.HasIndex(x => x.DoctorId);
        });

        // The insurers each doctor takes (one row per doctor who has chosen; see the model)
        mb.Entity<Models.DoctorInsurerChoice>(e =>
        {
            e.ToTable("doctor_insurer_choices");
            e.HasKey(x => x.DoctorId);
            e.Property(x => x.DoctorId).HasColumnName("doctor_id");
            e.Property(x => x.InsurerIds).HasColumnName("insurer_ids");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });

        // Where each doctor is paid (one per doctor), and the payouts made to them
        mb.Entity<Models.DoctorPayoutAccount>(e =>
        {
            e.ToTable("doctor_payout_accounts");
            e.HasKey(x => x.DoctorId);
            e.Property(x => x.DoctorId).HasColumnName("doctor_id");
            e.Property(x => x.Method).HasColumnName("method").HasConversion<string>();
            e.Property(x => x.AccountName).HasColumnName("account_name").HasMaxLength(120);
            e.Property(x => x.Operator).HasColumnName("operator").HasConversion<string>();
            e.Property(x => x.MobileNumber).HasColumnName("mobile_number").HasMaxLength(30);
            e.Property(x => x.BankName).HasColumnName("bank_name").HasMaxLength(120);
            e.Property(x => x.BankAccountNumber).HasColumnName("bank_account_number").HasMaxLength(60);
            e.Property(x => x.IsVerified).HasColumnName("is_verified");
            e.Property(x => x.VerifiedAt).HasColumnName("verified_at");
            e.Property(x => x.VerifiedByAdminId).HasColumnName("verified_by_admin_id");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });

        mb.Entity<Models.DoctorPayout>(e =>
        {
            e.ToTable("doctor_payouts");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.DoctorId).HasColumnName("doctor_id");
            e.Property(x => x.Amount).HasColumnName("amount").HasPrecision(10, 2);
            e.Property(x => x.PaidTo).HasColumnName("paid_to");
            e.Property(x => x.Reference).HasColumnName("reference").HasMaxLength(100);
            e.Property(x => x.Note).HasColumnName("note").HasMaxLength(300);
            e.Property(x => x.RecordedByAdminId).HasColumnName("recorded_by_admin_id");
            e.Property(x => x.PaidAt).HasColumnName("paid_at");
            e.HasIndex(x => x.DoctorId);
        });
    }
}
