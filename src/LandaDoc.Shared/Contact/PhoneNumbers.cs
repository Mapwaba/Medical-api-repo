using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace LandaDoc.Shared.Contact;

// Checks a phone number against the numbering plan of its country (every country, from
// libphonenumber's data in PhoneData.g.cs) and writes it the one way it is stored: international
// format without spaces, "+243991234567". The same rules run in the browser (registration and
// profile forms), in the services (they don't trust the browser) and, generated for Dart, in the
// mobile apps.
public static partial class PhoneNumbers
{
    // Used when a number is typed without its country code and no country is known
    public const string DefaultCountry = "CD";

    private static readonly Dictionary<string, PhoneRule> ByCountry =
        AllRules.ToDictionary(r => r.Country, StringComparer.OrdinalIgnoreCase);

    private static readonly ILookup<int, PhoneRule> ByCallingCode = AllRules.ToLookup(r => r.CallingCode);

    private static readonly ConcurrentDictionary<string, Regex> Patterns = new();

    public static IReadOnlyList<PhoneRule> Rules => AllRules;

    public static PhoneRule? RuleOf(string? country) =>
        country is not null && ByCountry.TryGetValue(country.Trim(), out var rule) ? rule : null;

    // "+243" for a country, or "" when it has none in the data
    public static string DialCode(string? country) => RuleOf(country) is { } r ? $"+{r.CallingCode}" : "";

    // A valid number for this country, written internationally, as the form's hint
    public static string Example(string? country) => RuleOf(country)?.Example ?? "";

    // The number in "+243991234567" form, or null when it isn't a valid number. A number starting
    // with + or 00 carries its own country; any other is read as a number of `country` (the
    // country picked next to the phone field, else DefaultCountry), with or without its leading 0.
    public static string? Normalize(string? input, string? country = null)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var text = input.Trim();
        // Spaces, dots, dashes, slashes and brackets are how people write numbers; letters aren't
        if (text.Any(c => !(char.IsDigit(c) || c is '+' or ' ' or '.' or '-' or '/' or '(' or ')' or ' '))) return null;
        if (text.LastIndexOf('+') > 0) return null;

        var digits = new string(text.Where(char.IsAsciiDigit).ToArray());
        var international = text.StartsWith('+');
        if (!international && digits.StartsWith("00"))
        {
            international = true;
            digits = digits[2..];
        }
        if (digits.Length is < 4 or > 17) return null;

        if (international)
        {
            // Calling codes are 1 to 3 digits and none is the start of another
            for (var length = 1; length <= 3 && length < digits.Length; length++)
            {
                if (!int.TryParse(digits[..length], out var code) || !ByCallingCode.Contains(code)) continue;
                var national = digits[length..];
                // The country picked first, so a +1 number is read as Canada's when Canada is picked
                var candidates = ByCallingCode[code].OrderByDescending(r => string.Equals(r.Country, country, StringComparison.OrdinalIgnoreCase));
                foreach (var rule in candidates)
                    if (NationalNumberOf(rule, national) is { } valid) return $"+{code}{valid}";
                return null;
            }
            return null;
        }

        var local = RuleOf(country) ?? RuleOf(DefaultCountry)!;
        return NationalNumberOf(local, digits) is { } n ? $"+{local.CallingCode}{n}" : null;
    }

    public static bool IsValid(string? input, string? country = null) => Normalize(input, country) is not null;

    // A number sent with a form, as it should be stored: blank clears it (null), the number
    // already stored is kept as it is (one saved before numbers were checked), any other must be
    // valid and is stored in international form. False when it isn't valid.
    public static bool TryAccept(string? input, string? stored, out string? value, string? country = null)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(input)) return true;
        if (stored is not null && input.Trim() == stored.Trim())
        {
            value = stored;
            return true;
        }
        value = Normalize(input, country);
        return value is not null;
    }

    // A Congolese number, the only kind DRC mobile money (M-Pesa, Airtel, Orange, Africell) can charge
    public static bool IsDrcNumber(string? input) =>
        Normalize(input, DefaultCountry)?.StartsWith($"+{RuleOf(DefaultCountry)!.CallingCode}", StringComparison.Ordinal) == true;

    // The national number as stored after the calling code: the digits as given when they are
    // valid, else without the national prefix (the 0 people dial at home), else null
    private static string? NationalNumberOf(PhoneRule rule, string digits)
    {
        var pattern = Patterns.GetOrAdd(rule.Country, _ => new Regex($"^(?:{rule.Pattern})$", RegexOptions.CultureInvariant));
        if (pattern.IsMatch(digits)) return digits;
        if (rule.NationalPrefix.Length > 0 && digits.StartsWith(rule.NationalPrefix)
            && pattern.IsMatch(digits[rule.NationalPrefix.Length..]))
            return digits[rule.NationalPrefix.Length..];
        return null;
    }
}

public sealed record PhoneRule(string Country, int CallingCode, string NationalPrefix, string Pattern, string Example);
