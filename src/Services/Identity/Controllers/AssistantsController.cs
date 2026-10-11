using System.Security.Claims;
using LandaDoc.Identity.Services;
using LandaDoc.Shared.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LandaDoc.Identity.Controllers;

// A doctor's assistants: accounts that sign in to the Doctor app and see only that doctor's
// appointments, schedule and payments (see LandaDoc.Shared.Security.DoctorAssistants).
[ApiController]
[Route("api/auth/assistants")]
[Authorize(Roles = "Doctor")]
public class AssistantsController(IAuthService auth, ILogger<AssistantsController> log) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> GetMine() => Ok(await auth.GetAssistantsAsync(DoctorId()));

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateAssistantRequest req)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        var result = await auth.CreateAssistantAsync(DoctorId(), req);
        if (result.Status == AuthResultStatus.Success)
            log.LogInformation("Doctor {DoctorId} added assistant {UserId}", DoctorId(), result.User!.Id);
        else
            log.LogInformation("Doctor {DoctorId} couldn't add an assistant: {Reason}", DoctorId(), result.Status);
        return result.Status switch
        {
            AuthResultStatus.Success => StatusCode(201, result.User),
            AuthResultStatus.WeakPassword => UnprocessableEntity(new
            {
                error = "The password doesn't meet the requirements",
                code = "weak_password",
                rules = result.FailedRules!.Select(r => r.ToString()),
            }),
            AuthResultStatus.PhoneAlreadyRegistered => Conflict(new { error = "Phone number already registered", code = "phone" }),
            _ => Conflict(new { error = "Email already registered", code = "email" }),
        };
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Remove(Guid id)
    {
        if (!await auth.RemoveAssistantAsync(DoctorId(), id)) return NotFound();
        log.LogInformation("Doctor {DoctorId} removed assistant {UserId}", DoctorId(), id);
        return NoContent();
    }

    private Guid DoctorId() => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
