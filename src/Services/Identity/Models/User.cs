using LandaDoc.Shared.Models;
namespace LandaDoc.Identity.Models;
public class User
{
public Guid Id { get; set; } = Guid.NewGuid();
public string Email { get; set; } = "";
public string PasswordHash { get; set; } = "";
public UserRole Role { get; set; } = UserRole.Patient;
public string? FirstName { get; set; }
public string? LastName { get; set; }
public string? Phone { get; set; }
public string? AvatarUrl { get; set; }
public DateOnly? DateOfBirth { get; set; }
public Gender? Gender { get; set; }
// Where the person lives: Country is an ISO 3166-1 code ("CD"), the rest free text
public string? Country { get; set; }
public string? Province { get; set; }
public string? City { get; set; }
public string? PostalCode { get; set; }
// ID card or passport number (patients)
public string? IdNumber { get; set; }
public bool IsActive { get; set; } = true;
public bool IsApproved { get; set; } = true; // false for new doctors
// For an assistant (UserRole.Assistant): the doctor they work for
public Guid? DoctorId { get; set; }
// For an assistant: the doctor's establishments they work at (empty = all of them). Their
// token carries these, and the services limit hours and appointments to them.
public List<Guid> ClinicIds { get; set; } = [];
public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
// When the person proved the email address is theirs with a code (see EmailVerificationCode).
// Null for accounts made before that check existed, and for accounts made by an admin or a doctor.
public DateTime? EmailVerifiedAt { get; set; }

public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
public ICollection<RefreshToken> RefreshTokens { get; set; } = [];

}



public class RefreshToken
{
public Guid Id { get; set; } = Guid.NewGuid();
public Guid UserId { get; set; }
public string TokenHash { get; set; } = ""; // stored hashed
public DateTime ExpiresAt { get; set; }
public bool IsRevoked { get; set; } = false;
public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
public User User { get; set; } = null!;
}

// A 6-digit code emailed to someone registering, before their account exists (so it's tied to
// the address, not a user). Only its hash is kept; it works once, for a few minutes, and only for
// a few wrong guesses. Registering with it creates the account.
public class EmailVerificationCode
{
public Guid Id { get; set; } = Guid.NewGuid();
public string Email { get; set; } = "";   // AccountUniqueness.NormalizeEmail
public string CodeHash { get; set; } = "";
public DateTime ExpiresAt { get; set; }
public int FailedAttempts { get; set; }
public DateTime? UsedAt { get; set; }
public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

// A 6-digit code sent to someone who forgot their password (see PasswordResets). Only its hash is
// kept; a code works once, for a few minutes, and only for a few wrong guesses.
public class PasswordResetCode
{
public Guid Id { get; set; } = Guid.NewGuid();
public Guid UserId { get; set; }
public string CodeHash { get; set; } = "";
public DateTime ExpiresAt { get; set; }
public int FailedAttempts { get; set; }
public DateTime? UsedAt { get; set; }
public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
public User User { get; set; } = null!;
}