using LandaDoc.Shared.Security;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Models;

namespace LandaDoc.Identity.Services;

// User is null when the account wasn't found (Status is then InvalidCredentials) or on a conflict
public record UpdateMeResult(AuthResultStatus Status, UserDto? User);

public enum AuthResultStatus
{
    Success,
    InvalidCredentials,
    AccountInactive,
    PendingApproval,
    EmailAlreadyRegistered,
    PhoneAlreadyRegistered,
    NameAlreadyRegistered,
    InvalidRefreshToken,
    WeakPassword,          // a doctor's password breaks PasswordPolicy (FailedRules says which rules)
    InvalidResetCode,      // forgotten password: wrong, expired, used or too-often-guessed code
    InvalidEmail,          // not an address mail can be sent to (EmailAddresses)
    InvalidPhone,          // not a valid number for its country (PhoneNumbers)
    InvalidEmailCode       // registering: the emailed code is missing, wrong, expired or guessed wrong too often
}

// What became of a "forgotten password" request. The caller always answers the same way, so
// nobody can find out from it whether an email has an account; this is for the logs only.
public enum PasswordResetRequestOutcome
{
    CodeSent,
    UnknownEmail,
    NotAllowed,   // inactive account, admin, or an assistant whose doctor is inactive
    TooSoon,      // a code was sent less than a minute ago, or too many this hour
}

public record AuthResult(AuthResultStatus Status, AuthResponse? Response = null, IReadOnlyList<PasswordRule>? FailedRules = null);

// User is the new assistant's account on success; FailedRules as in AuthResult
public record AssistantResult(AuthResultStatus Status, UserDto? User = null, IReadOnlyList<PasswordRule>? FailedRules = null);

public interface IAuthService
{
    Task<AuthResult> LoginAsync(LoginRequest req);
    Task<AuthResult> RefreshAsync(string refreshToken);
    Task<AuthResult> RegisterPatientAsync(RegisterPatientRequest req);
    Task<AuthResult> RegisterDoctorAsync(RegisterDoctorRequest req);
    Task<UserDto?> GetMeAsync(Guid userId);
    Task<UpdateMeResult> UpdateMeAsync(Guid userId, UpdateMeRequest req);
    Task<UserDto?> UpdateAddressAsync(Guid userId, UpdateAddressRequest req);
    Task<UserDto?> UpdatePhotoAsync(Guid userId, string? photoDataUrl);
    // InvalidCredentials when the current password is wrong; on success, fresh tokens for this session
    Task<AuthResult> ChangePasswordAsync(Guid userId, ChangePasswordRequest req);
    // Forgotten password: send a code by email/SMS, then set a new password with it (signs out everywhere)
    Task<PasswordResetRequestOutcome> RequestPasswordResetAsync(string email);
    Task<AuthResult> ResetPasswordAsync(ResetPasswordRequest req);
    Task<List<UserDto>> GetUsersAsync(UserRole? role);
    Task<UserCountsDto> GetUserCountsAsync();
    // A doctor's assistants (see LandaDoc.Shared.Security.DoctorAssistants)
    Task<List<UserDto>> GetAssistantsAsync(Guid doctorId);
    Task<AssistantResult> CreateAssistantAsync(Guid doctorId, CreateAssistantRequest req);
    Task<bool> RemoveAssistantAsync(Guid doctorId, Guid assistantId);
    Task<UserDto?> SetAssistantClinicsAsync(Guid doctorId, Guid assistantId, List<Guid> clinicIds);
}
