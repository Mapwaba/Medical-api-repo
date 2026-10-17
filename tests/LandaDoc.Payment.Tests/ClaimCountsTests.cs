using System.Security.Claims;
using LandaDoc.Payment.Controllers;
using LandaDoc.Payment.Data;
using LandaDoc.Payment.Models;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Models;
using LandaDoc.Shared.Security;
using MassTransit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LandaDoc.Payment.Tests;

// The numbers next to the menus: a doctor's claims to review and awaiting the insurer, a
// patient's claims waiting for the doctor's answer
public class ClaimCountsTests
{
    private readonly PaymentDbContext _db = new(new DbContextOptionsBuilder<PaymentDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static readonly Guid Doctor = Guid.NewGuid(), OtherDoctor = Guid.NewGuid();
    private static readonly Guid Patient = Guid.NewGuid(), Child = Guid.NewGuid(), Stranger = Guid.NewGuid();

    private InsuranceClaimsController As(Guid userId, string role, Guid? doctorId = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToString()), new(ClaimTypes.Role, role) };
        if (doctorId is not null) claims.Add(new Claim(DoctorAssistants.DoctorIdClaim, doctorId.Value.ToString()));
        return new InsuranceClaimsController(_db, Substitute.For<IPublishEndpoint>(), NullLogger<InsuranceClaimsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) },
            },
        };
    }

    private void Add(Guid doctorId, Guid patientId, InsuranceClaimStatus status, Guid? bookedBy = null)
    {
        var appointmentId = Guid.NewGuid();
        _db.InsuranceClaims.Add(new InsuranceClaim
        {
            AppointmentId = appointmentId, DoctorId = doctorId, PatientId = patientId,
            InsurerId = Guid.NewGuid(), InsurerName = "SONAS", MemberNumber = "M1", Amount = 25, Status = status,
        });
        _db.Payments.Add(new Models.Payment { AppointmentId = appointmentId, BookedByUserId = bookedBy ?? patientId });
        _db.SaveChanges();
    }

    private static InsuranceClaimCountsDto Counts(IActionResult result) =>
        Assert.IsType<InsuranceClaimCountsDto>(Assert.IsType<OkObjectResult>(result).Value);

    public ClaimCountsTests()
    {
        Add(Doctor, Patient, InsuranceClaimStatus.Submitted);
        Add(Doctor, Child, InsuranceClaimStatus.Submitted, bookedBy: Patient);   // filed by the parent
        Add(Doctor, Patient, InsuranceClaimStatus.Approved);
        Add(Doctor, Patient, InsuranceClaimStatus.Settled);
        Add(Doctor, Patient, InsuranceClaimStatus.Declined);
        Add(OtherDoctor, Stranger, InsuranceClaimStatus.Submitted);
    }

    [Fact]
    public async Task A_doctor_sees_claims_to_review_and_awaiting_the_insurer() =>
        Assert.Equal(new InsuranceClaimCountsDto(2, 1, 0), Counts(await As(Doctor, "Doctor").GetCounts()));

    [Fact]
    public async Task An_assistant_sees_their_doctors_numbers() =>
        Assert.Equal(new InsuranceClaimCountsDto(2, 1, 0), Counts(await As(Guid.NewGuid(), DoctorAssistants.Role, Doctor).GetCounts()));

    [Fact]
    public async Task A_patient_sees_their_claims_and_those_they_filed_for_family_still_waiting() =>
        Assert.Equal(new InsuranceClaimCountsDto(0, 0, 2), Counts(await As(Patient, "Patient").GetCounts()));

    [Fact]
    public async Task The_child_sees_only_their_own() =>
        Assert.Equal(new InsuranceClaimCountsDto(0, 0, 1), Counts(await As(Child, "Patient").GetCounts()));
}
