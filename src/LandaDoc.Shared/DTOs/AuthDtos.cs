using System.ComponentModel.DataAnnotations;
namespace LandaDoc.Shared.DTOs;

public record LoginRequest(
[Required, EmailAddress] string Email,
[Required, MinLength(8), MaxLength(100)] string Password
);
public record RegisterPatientRequest(
[Required, EmailAddress] string Email,
[Required, MinLength(8), MaxLength(100)] string Password,
[Required] string FirstName,
[Required] string LastName,
string? Phone,
DateOnly? DateOfBirth,
string? Gender,
// Where the patient lives (Country = ISO code, e.g. "CD") and their ID card / passport number.
// Optional here so older app versions can still register; the web app asks for the country.
[StringLength(2)] string? Country = null,
[StringLength(100)] string? Province = null,
[StringLength(100)] string? City = null,
[StringLength(20)] string? PostalCode = null,
[StringLength(50)] string? IdNumber = null,
// Optional profile picture (ProfilePhoto), kept as the account's AvatarUrl
[StringLength(LandaDoc.Shared.Models.ProfilePhoto.MaxLength)] string? PhotoDataUrl = null,
// The 6-digit code emailed by POST api/auth/email-code: proves the address is the person's own
[RegularExpression(@"^\s*\d{6}\s*$")] string? EmailCode = null
);

public record RegisterDoctorRequest(
[Required, EmailAddress] string Email,
[Required, MinLength(8), MaxLength(100)] string Password,
[Required] string FirstName,
[Required] string LastName,
string? Phone,
// Where the doctor lives (see RegisterPatientRequest); their ID documents are uploaded separately
[StringLength(2)] string? Country = null,
[StringLength(100)] string? Province = null,
[StringLength(100)] string? City = null,
[StringLength(20)] string? PostalCode = null,
// The 6-digit code emailed by POST api/auth/email-code (see RegisterPatientRequest)
[RegularExpression(@"^\s*\d{6}\s*$")] string? EmailCode = null
);

// Before an account is created, a 6-digit code is emailed to the address given, and registering
// needs it back. FirstName greets the person in the email; Language ("fr" or "en") picks the
// email's language (French when missing).
public record EmailCodeRequest(
    [Required, EmailAddress] string Email,
    [StringLength(100)] string? FirstName = null,
    [StringLength(2)] string? Language = null
);

// A doctor adds an assistant (see LandaDoc.Shared.Security.DoctorAssistants) with a first password
public record CreateAssistantRequest(
[Required, EmailAddress] string Email,
[Required, MinLength(8), MaxLength(100)] string Password,
[Required, StringLength(100)] string FirstName,
[Required, StringLength(100)] string LastName,
[StringLength(30)] string? Phone,
// The doctor's establishments the assistant works at; null or empty = all of them
List<Guid>? ClinicIds = null
);

public record UpdateAssistantClinicsRequest([Required] List<Guid> ClinicIds);

public record AuthResponse(string Token, string RefreshToken, UserDto User);
public record UserDto(
Guid Id, string Email, string Role,
string FirstName, string LastName,
string? Phone, string? AvatarUrl,
Guid? ProfileId,
bool IsApproved, bool IsActive,
DateOnly? DateOfBirth, string? Gender,
string? Country = null, string? Province = null, string? City = null, string? PostalCode = null,
string? IdNumber = null,
// When the account was created (UTC); for the Admin app's sign-up report
DateTime? CreatedAt = null,
// An assistant's establishments (empty = all of their doctor's); null for everyone else
List<Guid>? ClinicIds = null
);

public record UserCountsDto(int PatientCount, int DoctorCount);

// What a doctor sees about one of their patients (Doctor app's Patients page and patient file)
// A patient's name only (an account holder or a dependant), for showing on appointments
public record PatientNameDto(Guid Id, string FirstName, string LastName);

public record PatientContactDto(
    Guid Id, string FirstName, string LastName, string Email, string? Phone,
    DateOnly? DateOfBirth, string? Gender,
    // Set for a dependant (a child without an account): Email and Phone are then the guardian's
    string? GuardianName = null,
    // The patient's profile picture, if they added one (dependants have none)
    string? PhotoDataUrl = null
);

// A signed-in user editing their own account (name and phone; email stays the login)
// Why a browser session ended, reported by the web apps: "inactive" or "inactive-prompt-logout"
public record SessionEndedRequest([Required, StringLength(40)] string Reason);

public record UpdateMeRequest(
    [Required, StringLength(100)] string FirstName,
    [Required, StringLength(100)] string LastName,
    [StringLength(30)] string? Phone
);

// A patient sets, or with null removes, their profile picture (ProfilePhoto). Doctors keep
// theirs on the doctor profile instead.
public record UpdatePhotoRequest([StringLength(LandaDoc.Shared.Models.ProfilePhoto.MaxLength)] string? PhotoDataUrl);

// Where someone lives, and (patients) their ID card / passport number. Country is an ISO code.
public record UpdateAddressRequest(
    [Required, StringLength(2)] string Country,
    [StringLength(100)] string? Province,
    [StringLength(100)] string? City,
    [StringLength(20)] string? PostalCode,
    [StringLength(50)] string? IdNumber
);

// "Have you forgotten your password?": ask for a code by email/SMS, then set a new password with it
public record ForgotPasswordRequest([Required, EmailAddress] string Email);

public record ResetPasswordRequest(
    [Required, EmailAddress] string Email,
    [Required, RegularExpression(@"^\s*\d{6}\s*$")] string Code,
    [Required, MinLength(8), StringLength(200)] string NewPassword
);

public record ChangePasswordRequest(
    [Required] string CurrentPassword,
    [Required, MinLength(8), StringLength(200)] string NewPassword
);
