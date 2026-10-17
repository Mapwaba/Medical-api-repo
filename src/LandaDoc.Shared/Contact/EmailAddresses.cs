using System.Text.RegularExpressions;

namespace LandaDoc.Shared.Contact;

// A stricter check than [EmailAddress] (which accepts "a@b"): the address must be one mail can
// actually be sent to — name@domain.tld, with a real top-level domain of letters — whatever the
// country. Accented letters are allowed (internationalised addresses); spaces, two @ and
// dots at the ends or doubled are not. Used by the forms, the services and (in Dart) the apps.
public static partial class EmailAddresses
{
    [GeneratedRegex(@"^[\p{L}\p{N}!#$%&'*+/=?^_`{|}~-]+(?:\.[\p{L}\p{N}!#$%&'*+/=?^_`{|}~-]+)*@(?:[\p{L}\p{N}](?:[\p{L}\p{N}-]{0,61}[\p{L}\p{N}])?\.)+\p{L}{2,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static bool IsValid(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        var text = email.Trim();
        var at = text.IndexOf('@');
        return text.Length <= 254 && at is > 0 and <= 64 && Pattern().IsMatch(text);
    }
}
