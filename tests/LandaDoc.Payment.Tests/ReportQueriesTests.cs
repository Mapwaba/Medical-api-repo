using LandaDoc.Payment.Data;
using LandaDoc.Payment.Models;
using LandaDoc.Payment.Services;
using LandaDoc.Shared.Models;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Tests;

// The lists behind the patient's and the admin's reports
public class ReportQueriesTests
{
    private readonly PaymentDbContext _db = new(new DbContextOptionsBuilder<PaymentDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private ReportQueries Reports() => new(_db);

    private static readonly Guid Parent = Guid.NewGuid();
    private static readonly Guid Child = Guid.NewGuid();
    private static readonly Guid Stranger = Guid.NewGuid();

    // A booking's Pending row (who booked is only recorded there) and its Completed row
    private (Models.Payment Pending, Models.Payment Paid) Booking(Guid patientId, Guid? bookedBy, PaymentProvider provider, DateTime paidAt)
    {
        var appointmentId = Guid.NewGuid();
        var pending = new Models.Payment
        {
            AppointmentId = appointmentId, PatientId = patientId, BookedByUserId = bookedBy,
            GrossAmount = 50, PlatformFee = 8, NetAmount = 42, CreatedAt = paidAt.AddMinutes(-5),
        };
        var paid = new Models.Payment
        {
            AppointmentId = appointmentId, PatientId = patientId,
            GrossAmount = 50, PlatformFee = 8, NetAmount = 42,
            Status = PaymentStatus.Completed, Provider = provider, CreatedAt = paidAt,
        };
        _db.Payments.AddRange(pending, paid);
        _db.SaveChanges();
        return (pending, paid);
    }

    [Fact]
    public async Task A_patient_sees_their_bookings_and_those_they_made_for_family_but_no_one_elses()
    {
        var own = Booking(Parent, null, PaymentProvider.Stripe, DateTime.UtcNow);
        var forChild = Booking(Child, Parent, PaymentProvider.Stripe, DateTime.UtcNow);
        Booking(Stranger, null, PaymentProvider.Stripe, DateTime.UtcNow);

        var rows = await Reports().PatientPaymentsAsync(Parent);

        // Both rows of each booking, including the Completed row that doesn't repeat who booked
        Assert.Equal(4, rows.Count);
        Assert.Equal(
            new[] { own.Paid.AppointmentId, forChild.Paid.AppointmentId }.Order(),
            rows.Select(r => r.AppointmentId).Distinct().Order());
    }

    [Fact]
    public async Task Family_members_claims_and_refunds_are_in_the_parents_lists()
    {
        var forChild = Booking(Child, Parent, PaymentProvider.Insurance, DateTime.UtcNow);
        _db.InsuranceClaims.Add(new InsuranceClaim { AppointmentId = forChild.Paid.AppointmentId, PatientId = Child, InsurerName = "SONAS", Amount = 50 });
        _db.Refunds.Add(new Refund { AppointmentId = forChild.Paid.AppointmentId, PatientId = Child, Amount = 25, PaidAmount = 50, Percent = 50 });
        var other = Booking(Stranger, null, PaymentProvider.Insurance, DateTime.UtcNow);
        _db.InsuranceClaims.Add(new InsuranceClaim { AppointmentId = other.Paid.AppointmentId, PatientId = Stranger, InsurerName = "SONAS", Amount = 50 });
        _db.SaveChanges();

        Assert.Single(await Reports().PatientClaimsAsync(Parent));
        Assert.Single(await Reports().PatientRefundsAsync(Parent));
        Assert.Empty(await Reports().PatientRefundsAsync(Stranger));
    }

    [Fact]
    public async Task Mobile_money_rows_carry_the_operator_of_the_prompt_that_succeeded()
    {
        var booking = Booking(Parent, null, PaymentProvider.MokoAfrika, DateTime.UtcNow);
        // A failed M-Pesa prompt, then a successful Airtel one, then a later unanswered Orange one
        _db.MobileMoneyAttempts.AddRange(
            new MobileMoneyAttempt { PaymentId = booking.Pending.Id, Operator = MobileMoneyOperator.Mpesa, Outcome = "Failed", CreatedAt = DateTime.UtcNow.AddMinutes(-3) },
            new MobileMoneyAttempt { PaymentId = booking.Pending.Id, Operator = MobileMoneyOperator.Airtel, Outcome = "Success", CreatedAt = DateTime.UtcNow.AddMinutes(-2) },
            new MobileMoneyAttempt { PaymentId = booking.Pending.Id, Operator = MobileMoneyOperator.Orange, CreatedAt = DateTime.UtcNow.AddMinutes(-1) });
        _db.SaveChanges();

        var rows = await Reports().PatientPaymentsAsync(Parent);

        Assert.Equal(MobileMoneyOperator.Airtel, rows.Single(r => r.Status == PaymentStatus.Completed).Operator);
        Assert.Null(rows.Single(r => r.Status == PaymentStatus.Pending).Operator);   // not a mobile money row
    }

    [Fact]
    public async Task The_admin_lists_are_limited_to_the_dates_asked_for()
    {
        var october = new DateTime(2026, 10, 5, 12, 0, 0, DateTimeKind.Utc);
        Booking(Parent, null, PaymentProvider.Stripe, october);
        Booking(Stranger, null, PaymentProvider.Stripe, october.AddMonths(-1));
        _db.DoctorPayouts.AddRange(
            new DoctorPayout { Amount = 100, PaidTo = "M-Pesa", PaidAt = october },
            new DoctorPayout { Amount = 100, PaidTo = "M-Pesa", PaidAt = october.AddMonths(1) });
        _db.SaveChanges();

        // Dates from the query string arrive without a time zone
        var from = new DateTime(2026, 10, 1);
        var to = new DateTime(2026, 11, 1);

        Assert.All(await Reports().AllPaymentsAsync(from, to), p => Assert.Equal(10, p.CreatedAt.Month));
        Assert.Single(await Reports().AllPayoutsAsync(from, to));
        Assert.Equal(4, (await Reports().AllPaymentsAsync(null, null)).Count);
    }
}
