namespace LandaDoc.Identity.Services;

public interface ITokenService
{
    string GenerateAccessToken(Guid userId, string email, string role, string? country = null, Guid? doctorId = null,
        IEnumerable<Guid>? clinicIds = null);
    string GenerateRefreshToken();
    string HashRefreshToken(string token);
}
