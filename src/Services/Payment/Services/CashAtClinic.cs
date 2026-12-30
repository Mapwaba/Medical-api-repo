using System.Security.Cryptography;
using LandaDoc.Payment.Data;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Services;

// Cash at the clinic (decided 2026-12-23): a 40% deposit online, the rest in cash to the doctor
public static class CashAtClinic
{
    // Every doctor takes cash until they switch it off (DoctorCashChoice)
    public static async Task<bool> AcceptedByAsync(PaymentDbContext db, Guid doctorId, CancellationToken ct = default) =>
        await db.DoctorCashChoices.FindAsync([doctorId], ct) is not { AcceptsCash: false };

    // The code the patient gives the doctor with the cash: 6 digits, leading zeros kept
    public static string NewCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    // Codes are typed by hand: spaces and dashes don't count ("123 456", "123-456")
    public static bool Matches(string? expected, string? typed) =>
        expected is not null && typed is not null
        && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(expected),
            System.Text.Encoding.ASCII.GetBytes(new string(typed.Where(char.IsDigit).ToArray())));
}
