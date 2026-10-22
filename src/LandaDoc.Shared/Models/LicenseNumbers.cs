namespace LandaDoc.Shared.Models;

// A doctor's licence (medical-council) number: exactly 5 digits, a leading zero allowed ("01234").
// Numbers saved before the rule are kept until someone changes them, like old phone numbers.
public static class LicenseNumbers
{
    public const int Length = 5;

    public static bool IsValid(string? number)
    {
        var n = number?.Trim();
        return n is { Length: Length } && n.All(char.IsAsciiDigit);
    }
}
