using System.Security.Cryptography;
using System.Text;
using LandaDoc.Shared.Security;
using LandaDoc.Identity.Data;
using LandaDoc.Identity.Models;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Identity.Services;

public class AuthService(
    IdentityDbContext db,
    IPasswordHasher hasher,
    ITokenService tokens,
    IPublishEndpoint bus,
    IConfiguration? cfg = null) : IAuthService
{
    private readonly EmailCodes _emailCodes = new(db, bus);

    // Registering needs the code emailed by POST api/auth/email-code (EmailVerification:Required,
    // on unless set to false, e.g. while no email provider is set up yet)
    private bool EmailCodeRequired => cfg?.GetValue("EmailVerification:Required", true) ?? true;

    // Checked last, once everything else about the registration is fine, so a refusal for another
    // reason (a phone already used, say) leaves the code usable for the corrected form. Returns
    // false when the code is needed and wrong; verifiedAt is when the address was proven, if it was.
    private async Task<(bool Ok, DateTime? VerifiedAt)> CheckEmailCodeAsync(string email, string? code)
    {
        if (!EmailCodeRequired && string.IsNullOrWhiteSpace(code)) return (true, null);
        return await _emailCodes.CheckAsync(email, code) ? (true, DateTime.UtcNow) : (false, null);
    }
    public async Task<AuthResult> LoginAsync(LoginRequest req)
    {
        var email = AccountUniqueness.NormalizeEmail(req.Email);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email.ToLower() == email);
        if (user is null || !hasher.Verify(req.Password, user.PasswordHash))
            return new AuthResult(AuthResultStatus.InvalidCredentials);
        if (!user.IsActive || !await AssistantsDoctorIsActiveAsync(user))
            return new AuthResult(AuthResultStatus.AccountInactive);
        // Pending-approval doctors can still log in — they need to reach /me and
        // /api/doctors/me to build their profile and check status while waiting.
        // Approval gates what they can DO (e.g. booking-related endpoints), not login.

        var response = await IssueTokensAsync(user, includeProfile: true);
        return new AuthResult(AuthResultStatus.Success, response);
    }

    public async Task<AuthResult> RefreshAsync(string refreshToken)
    {
        var hash = tokens.HashRefreshToken(refreshToken);
        var stored = await db.RefreshTokens
            .Include(r => r.User)
            .FirstOrDefaultAsync(r => r.TokenHash == hash
                && !r.IsRevoked
                && r.ExpiresAt > DateTime.UtcNow);
        if (stored is null || !stored.User.IsActive || !await AssistantsDoctorIsActiveAsync(stored.User))
            return new AuthResult(AuthResultStatus.InvalidRefreshToken);

        // Rotate: revoke old, issue new
        stored.IsRevoked = true;
        var response = await IssueTokensAsync(stored.User, includeProfile: false);
        return new AuthResult(AuthResultStatus.Success, response);
    }

    public async Task<AuthResult> RegisterPatientAsync(RegisterPatientRequest req)
    {
        if (AccountUniqueness.CheckFormat(req.Email, req.Phone, req.Country, out var phone) is { } badFormat)
            return new AuthResult(badFormat);

        var conflict = await AccountUniqueness.FindConflictAsync(
            db, req.Email, req.Phone, req.FirstName, req.LastName, UserRole.Patient);
        if (conflict is not null) return new AuthResult(conflict.Value);

        var (emailOk, emailVerifiedAt) = await CheckEmailCodeAsync(req.Email, req.EmailCode);
        if (!emailOk) return new AuthResult(AuthResultStatus.InvalidEmailCode);

        Enum.TryParse<Gender>(req.Gender, true, out var gender);

        var user = new User
        {
            Email = req.Email.Trim(),
            PasswordHash = hasher.Hash(req.Password),
            Role = UserRole.Patient,
            FirstName = req.FirstName.Trim(),
            LastName = req.LastName.Trim(),
            Phone = phone,
            DateOfBirth = req.DateOfBirth,
            Gender = string.IsNullOrEmpty(req.Gender) ? null : gender,
            Country = CountryCode(req.Country),
            Province = Clean(req.Province),
            City = Clean(req.City),
            PostalCode = Clean(req.PostalCode),
            IdNumber = Clean(req.IdNumber),
            AvatarUrl = req.PhotoDataUrl, // the controller checked it's a ProfilePhoto
            EmailVerifiedAt = emailVerifiedAt,
            IsActive = true,
            IsApproved = true // patients are auto-approved; doctors require admin approval
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        await bus.Publish(new UserRegisteredEvent(
            UserId: user.Id,
            Email: user.Email,
            Role: user.Role.ToString(),
            FirstName: user.FirstName ?? "",
            LastName: user.LastName ?? "",
            Phone: user.Phone,
            OccurredAt: DateTime.UtcNow
        ));

        var response = await IssueTokensAsync(user, includeProfile: true);
        return new AuthResult(AuthResultStatus.Success, response);
    }

    public async Task<AuthResult> RegisterDoctorAsync(RegisterDoctorRequest req)
    {
        var weak = PasswordPolicy.Check(req.Password, req.FirstName, req.LastName, req.Email);
        if (weak.Count > 0) return new AuthResult(AuthResultStatus.WeakPassword, FailedRules: weak);
        if (AccountUniqueness.CheckFormat(req.Email, req.Phone, req.Country, out var phone) is { } badFormat)
            return new AuthResult(badFormat);

        var conflict = await AccountUniqueness.FindConflictAsync(
            db, req.Email, req.Phone, req.FirstName, req.LastName, UserRole.Doctor);
        if (conflict is not null) return new AuthResult(conflict.Value);

        var (emailOk, emailVerifiedAt) = await CheckEmailCodeAsync(req.Email, req.EmailCode);
        if (!emailOk) return new AuthResult(AuthResultStatus.InvalidEmailCode);

        var user = new User
        {
            Email = req.Email.Trim(),
            PasswordHash = hasher.Hash(req.Password),
            Role = UserRole.Doctor,
            FirstName = req.FirstName.Trim(),
            LastName = req.LastName.Trim(),
            Phone = phone,
            Country = CountryCode(req.Country),
            Province = Clean(req.Province),
            City = Clean(req.City),
            PostalCode = Clean(req.PostalCode),
            EmailVerifiedAt = emailVerifiedAt,
            IsActive = true,
            IsApproved = false // doctors require admin approval before they can log in
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        await bus.Publish(new UserRegisteredEvent(
            UserId: user.Id,
            Email: user.Email,
            Role: user.Role.ToString(),
            FirstName: user.FirstName ?? "",
            LastName: user.LastName ?? "",
            Phone: user.Phone,
            OccurredAt: DateTime.UtcNow
        ));

        var response = await IssueTokensAsync(user, includeProfile: true);
        return new AuthResult(AuthResultStatus.Success, response);
    }

    public async Task<UserDto?> GetMeAsync(Guid userId)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        return user is null ? null : MapToDto(user);
    }

    public async Task<List<UserDto>> GetUsersAsync(UserRole? role)
    {
        var query = db.Users.AsQueryable();
        if (role is not null) query = query.Where(u => u.Role == role);
        var users = await query.OrderBy(u => u.LastName).ToListAsync();
        // Without photos: the Admin app's lists don't show them, and they'd make the list heavy.
        // With the sign-up date, for the Admin app's sign-up report.
        return users.Select(u => MapToDto(u) with { AvatarUrl = null, CreatedAt = u.CreatedAt }).ToList();
    }

    public async Task<UserCountsDto> GetUserCountsAsync()
    {
        var patientCount = await db.Users.CountAsync(u => u.Role == UserRole.Patient);
        var doctorCount = await db.Users.CountAsync(u => u.Role == UserRole.Doctor && u.IsApproved && u.IsActive);
        return new UserCountsDto(patientCount, doctorCount);
    }

    public async Task<UpdateMeResult> UpdateMeAsync(Guid userId, UpdateMeRequest req)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null) return new UpdateMeResult(AuthResultStatus.InvalidCredentials, null);

        // Only check what changes, so someone who already shares a value can still save other fields
        // (and a number saved before numbers were checked stays as it is until it's changed)
        var phoneChanged = AccountUniqueness.NormalizePhone(req.Phone) != AccountUniqueness.NormalizePhone(user.Phone);
        string? newPhone = user.Phone;
        if (phoneChanged)
        {
            if (AccountUniqueness.CheckFormat(null, req.Phone, user.Country, out newPhone) is { } badFormat)
                return new UpdateMeResult(badFormat, null);
        }
        var nameChanged = AccountUniqueness.NormalizeName(req.FirstName) != AccountUniqueness.NormalizeName(user.FirstName)
            || AccountUniqueness.NormalizeName(req.LastName) != AccountUniqueness.NormalizeName(user.LastName);
        var conflict = await AccountUniqueness.FindConflictAsync(db, null,
            phoneChanged ? req.Phone : null,
            nameChanged ? req.FirstName : null, nameChanged ? req.LastName : null,
            user.Role, exceptUserId: user.Id);
        if (conflict is not null) return new UpdateMeResult(conflict.Value, null);

        user.FirstName = req.FirstName.Trim();
        user.LastName = req.LastName.Trim();
        user.Phone = newPhone;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return new UpdateMeResult(AuthResultStatus.Success, MapToDto(user));
    }

    public async Task<UserDto?> UpdateAddressAsync(Guid userId, UpdateAddressRequest req)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null) return null;

        user.Country = CountryCode(req.Country);
        user.Province = Clean(req.Province);
        user.City = Clean(req.City);
        user.PostalCode = Clean(req.PostalCode);
        user.IdNumber = Clean(req.IdNumber);
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return MapToDto(user);
    }

    // null removes the photo; callers check a new one is a ProfilePhoto first
    public async Task<UserDto?> UpdatePhotoAsync(Guid userId, string? photoDataUrl)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null) return null;

        user.AvatarUrl = photoDataUrl;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return MapToDto(user);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // Callers check Locations.IsCountry first; stored upper-case ("CD")
    private static string? CountryCode(string? value) => Clean(value)?.ToUpperInvariant();

    public async Task<AuthResult> ChangePasswordAsync(Guid userId, ChangePasswordRequest req)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null || !hasher.Verify(req.CurrentPassword, user.PasswordHash))
            return new AuthResult(AuthResultStatus.InvalidCredentials);

        // Doctors' (and their assistants') passwords follow the stricter policy
        if (user.Role is UserRole.Doctor or UserRole.Assistant)
        {
            var weak = PasswordPolicy.Check(req.NewPassword, user.FirstName, user.LastName, user.Email);
            if (weak.Count > 0) return new AuthResult(AuthResultStatus.WeakPassword, FailedRules: weak);
        }

        user.PasswordHash = hasher.Hash(req.NewPassword);
        user.UpdatedAt = DateTime.UtcNow;

        // Sign out every other session (other browsers/devices) by revoking their refresh
        // tokens, then hand this session fresh tokens so the user stays logged in here.
        await db.RefreshTokens
            .Where(r => r.UserId == userId && !r.IsRevoked)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsRevoked, true));

        var response = await IssueTokensAsync(user, includeProfile: true); // also saves the new hash
        return new AuthResult(AuthResultStatus.Success, response);
    }

    // ── Forgotten password ──────────────────────────────────────────────

    public const int ResetCodeValidMinutes = 15;
    public const int ResetCodeMaxGuesses = 5;
    private static readonly TimeSpan ResetCodeResendDelay = TimeSpan.FromMinutes(1);
    private const int ResetCodesPerHour = 5;

    public async Task<PasswordResetRequestOutcome> RequestPasswordResetAsync(string email)
    {
        var normalized = AccountUniqueness.NormalizeEmail(email);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email.ToLower() == normalized);
        if (user is null) return PasswordResetRequestOutcome.UnknownEmail;
        // Admins reset their password another way (the Admin website has no "forgotten password")
        if (!user.IsActive || user.Role == UserRole.Admin || !await AssistantsDoctorIsActiveAsync(user))
            return PasswordResetRequestOutcome.NotAllowed;

        var now = DateTime.UtcNow;
        var recent = await db.PasswordResetCodes
            .Where(c => c.UserId == user.Id && c.CreatedAt > now.AddHours(-1))
            .Select(c => c.CreatedAt)
            .ToListAsync();
        if (recent.Count >= ResetCodesPerHour || recent.Any(t => t > now - ResetCodeResendDelay))
            return PasswordResetRequestOutcome.TooSoon;

        // Only the newest code works
        var older = await db.PasswordResetCodes.Where(c => c.UserId == user.Id && c.UsedAt == null).ToListAsync();
        foreach (var c in older) c.UsedAt = now;

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        db.PasswordResetCodes.Add(new PasswordResetCode
        {
            UserId = user.Id,
            CodeHash = HashResetCode(user.Id, code),
            ExpiresAt = now.AddMinutes(ResetCodeValidMinutes),
            CreatedAt = now,
        });
        await db.SaveChangesAsync();

        await bus.Publish(new PasswordResetRequestedEvent(
            UserId: user.Id,
            Email: user.Email,
            Phone: user.Phone,
            FirstName: user.FirstName ?? "",
            Code: code,
            ValidMinutes: ResetCodeValidMinutes,
            OccurredAt: now));
        return PasswordResetRequestOutcome.CodeSent;
    }

    public async Task<AuthResult> ResetPasswordAsync(ResetPasswordRequest req)
    {
        var normalized = AccountUniqueness.NormalizeEmail(req.Email);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email.ToLower() == normalized);
        if (user is null) return new AuthResult(AuthResultStatus.InvalidResetCode);

        var now = DateTime.UtcNow;
        var reset = await db.PasswordResetCodes
            .Where(c => c.UserId == user.Id && c.UsedAt == null && c.ExpiresAt > now)
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync();
        if (reset is null || reset.FailedAttempts >= ResetCodeMaxGuesses)
            return new AuthResult(AuthResultStatus.InvalidResetCode);

        var given = Encoding.UTF8.GetBytes(HashResetCode(user.Id, req.Code.Trim()));
        if (!CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(reset.CodeHash)))
        {
            reset.FailedAttempts++;
            await db.SaveChangesAsync();
            return new AuthResult(AuthResultStatus.InvalidResetCode);
        }

        // Same rules as changing it while signed in; the code stays usable to try another password
        if (user.Role is UserRole.Doctor or UserRole.Assistant)
        {
            var weak = PasswordPolicy.Check(req.NewPassword, user.FirstName, user.LastName, user.Email);
            if (weak.Count > 0) return new AuthResult(AuthResultStatus.WeakPassword, FailedRules: weak);
        }

        user.PasswordHash = hasher.Hash(req.NewPassword);
        user.UpdatedAt = now;
        reset.UsedAt = now;

        // Whoever might have been using the old password is signed out everywhere
        var sessions = await db.RefreshTokens.Where(r => r.UserId == user.Id && !r.IsRevoked).ToListAsync();
        foreach (var s in sessions) s.IsRevoked = true;

        await db.SaveChangesAsync();
        return new AuthResult(AuthResultStatus.Success);
    }

    private static string HashResetCode(Guid userId, string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{userId:N}:{code}")));

    // An assistant can only sign in while the doctor they work for has an active account
    private async Task<bool> AssistantsDoctorIsActiveAsync(User user) =>
        user.Role != UserRole.Assistant
        || await db.Users.AnyAsync(d => d.Id == user.DoctorId && d.Role == UserRole.Doctor && d.IsActive);

    // ── A doctor's assistants ───────────────────────────────────────────

    public async Task<List<UserDto>> GetAssistantsAsync(Guid doctorId)
    {
        var assistants = await db.Users
            .Where(u => u.Role == UserRole.Assistant && u.DoctorId == doctorId)
            .OrderBy(u => u.LastName).ThenBy(u => u.FirstName)
            .ToListAsync();
        return assistants.Select(MapToDto).ToList();
    }

    // The doctor chooses the first password and gives it to the assistant, who can change it later
    public async Task<AssistantResult> CreateAssistantAsync(Guid doctorId, CreateAssistantRequest req)
    {
        var weak = PasswordPolicy.Check(req.Password, req.FirstName, req.LastName, req.Email);
        if (weak.Count > 0) return new AssistantResult(AuthResultStatus.WeakPassword, FailedRules: weak);

        var doctor = await db.Users.FirstAsync(u => u.Id == doctorId);
        if (AccountUniqueness.CheckFormat(req.Email, req.Phone, doctor.Country, out var phone) is { } badFormat)
            return new AssistantResult(badFormat);

        // Email and phone are unique across all accounts; the same name may work for two doctors
        var conflict = await AccountUniqueness.FindConflictAsync(db, req.Email, req.Phone, null, null, UserRole.Assistant);
        if (conflict is not null) return new AssistantResult(conflict.Value);

        var user = new User
        {
            Email = req.Email.Trim(),
            PasswordHash = hasher.Hash(req.Password),
            Role = UserRole.Assistant,
            DoctorId = doctorId,
            ClinicIds = (req.ClinicIds ?? []).Distinct().ToList(),
            FirstName = req.FirstName.Trim(),
            LastName = req.LastName.Trim(),
            Phone = phone,
            Country = doctor.Country, // works where the doctor works
            IsActive = true,
            IsApproved = true
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        await bus.Publish(new UserRegisteredEvent(
            UserId: user.Id,
            Email: user.Email,
            Role: user.Role.ToString(),
            FirstName: user.FirstName ?? "",
            LastName: user.LastName ?? "",
            Phone: user.Phone,
            OccurredAt: DateTime.UtcNow
        ));

        return new AssistantResult(AuthResultStatus.Success, MapToDto(user));
    }

    // Deletes the assistant's account (their sessions end with it). False when it isn't one of
    // this doctor's assistants.
    // Which of the doctor's establishments an assistant works at (empty = all). It takes effect
    // in the assistant's next token, within a quarter of an hour at most.
    public async Task<UserDto?> SetAssistantClinicsAsync(Guid doctorId, Guid assistantId, List<Guid> clinicIds)
    {
        var assistant = await db.Users.FirstOrDefaultAsync(u =>
            u.Id == assistantId && u.Role == UserRole.Assistant && u.DoctorId == doctorId);
        if (assistant is null) return null;
        assistant.ClinicIds = clinicIds.Distinct().ToList();
        assistant.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return MapToDto(assistant);
    }

    public async Task<bool> RemoveAssistantAsync(Guid doctorId, Guid assistantId)
    {
        var assistant = await db.Users.FirstOrDefaultAsync(u =>
            u.Id == assistantId && u.Role == UserRole.Assistant && u.DoctorId == doctorId);
        if (assistant is null) return false;

        db.Users.Remove(assistant);
        await db.SaveChangesAsync();
        return true;
    }

    private async Task<AuthResponse> IssueTokensAsync(User user, bool includeProfile)
    {
        var accessToken = tokens.GenerateAccessToken(user.Id, user.Email, user.Role.ToString(), user.Country, user.DoctorId,
            user.Role == UserRole.Assistant ? user.ClinicIds : null);
        var refreshToken = tokens.GenerateRefreshToken();

        db.RefreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            TokenHash = tokens.HashRefreshToken(refreshToken),
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        });
        await db.SaveChangesAsync();

        var userDto = includeProfile ? MapToDto(user) : null;

        return new AuthResponse(accessToken, refreshToken, userDto!);
    }

    private static UserDto MapToDto(User user) => new(
        user.Id, user.Email, user.Role.ToString(),
        user.FirstName ?? "", user.LastName ?? "", user.Phone, user.AvatarUrl, null,
        user.IsApproved, user.IsActive, user.DateOfBirth, user.Gender?.ToString(),
        user.Country, user.Province, user.City, user.PostalCode, user.IdNumber,
        ClinicIds: user.Role == UserRole.Assistant ? user.ClinicIds : null);
}
