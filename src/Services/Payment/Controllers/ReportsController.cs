using System.Security.Claims;
using LandaDoc.Payment.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LandaDoc.Payment.Controllers;

// The lists behind the Daily / Weekly / Monthly reports (see ReportQueries). The doctor's report
// uses the Payments page's own lists (api/payments/doctor/me, api/insurance-claims/doctor/me).
[ApiController]
[Route("api/reports")]
public class ReportsController(ReportQueries reports) : ControllerBase
{
    // ── Patient: their bookings and the ones they made for family members ──

    [HttpGet("patient/me/payments")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> MyPayments() => Ok(await reports.PatientPaymentsAsync(CallerId()));

    [HttpGet("patient/me/claims")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> MyClaims() => Ok(await reports.PatientClaimsAsync(CallerId()));

    [HttpGet("patient/me/refunds")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> MyRefunds() => Ok(await reports.PatientRefundsAsync(CallerId()));

    // ── Admin: everyone's, created in [from, to) ──

    [HttpGet("admin/payments")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Payments([FromQuery] DateTime? from, [FromQuery] DateTime? to) =>
        Ok(await reports.AllPaymentsAsync(from, to));

    [HttpGet("admin/refunds")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Refunds([FromQuery] DateTime? from, [FromQuery] DateTime? to) =>
        Ok(await reports.AllRefundsAsync(from, to));

    [HttpGet("admin/payouts")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Payouts([FromQuery] DateTime? from, [FromQuery] DateTime? to) =>
        Ok(await reports.AllPayoutsAsync(from, to));

    private Guid CallerId() => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
