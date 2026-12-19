using LandaDoc.Shared.Contact;

namespace LandaDoc.Identity.Tests;

// Phone numbers checked against their country's numbering plan; emails mail can reach
public class ContactFormatTests
{
    [Theory]
    [InlineData("+243 991 234 567", null, "+243991234567")]     // DRC, international, spaced
    [InlineData("0991234567", "CD", "+243991234567")]           // DRC, the way it's dialled at home
    [InlineData("991234567", "CD", "+243991234567")]            // DRC, without the 0
    [InlineData("0810000001", null, "+243810000001")]           // no country: read as DRC
    [InlineData("00243 81-000-0001", null, "+243810000001")]    // 00 instead of +
    [InlineData("06 12 34 56 78", "FR", "+33612345678")]        // France
    [InlineData("+1 (416) 234-5678", "CA", "+14162345678")]     // Canada, with brackets
    [InlineData("+1 416 234 5678", "US", "+14162345678")]       // same +1 plan, other country picked
    [InlineData("0712 345 678", "KE", "+254712345678")]         // Kenya
    [InlineData("+250 788 123 456", null, "+250788123456")]     // Rwanda
    [InlineData("07400 123456", "GB", "+447400123456")]         // United Kingdom
    public void Valid_numbers_are_stored_internationally(string input, string? country, string? expected) =>
        Assert.Equal(expected, PhoneNumbers.Normalize(input, country));

    [Theory]
    [InlineData("12345", "CD")]                 // too short for the DRC
    [InlineData("0991234567890", "CD")]         // too long
    [InlineData("+243 123", null)]
    [InlineData("call me", "CD")]               // letters
    [InlineData("+243+991234567", null)]        // two +
    [InlineData("+999 1234567", null)]          // no such calling code
    [InlineData("0612345678", "CD")]            // a French mobile read as Congolese
    public void Invalid_numbers_are_refused(string input, string? country) =>
        Assert.Null(PhoneNumbers.Normalize(input, country));

    // Clinic, workplace and insurer phones: blank clears, an old unchecked number may stay, a new one must be valid
    [Theory]
    [InlineData("", "081 old", true, null)]
    [InlineData("081 old", "081 old", true, "081 old")]
    [InlineData("0991234567", "081 old", true, "+243991234567")]
    [InlineData("0991234567", null, true, "+243991234567")]
    [InlineData("12345", null, false, null)]
    public void Form_numbers_are_accepted_kept_or_refused(string input, string? stored, bool accepted, string? value)
    {
        Assert.Equal(accepted, PhoneNumbers.TryAccept(input, stored, out var result));
        Assert.Equal(value, result);
    }

    // Mobile money charges Congolese accounts (the old FreshPay sandbox test numbers are valid ones too)
    [Theory]
    [InlineData("0810000001", true)]
    [InlineData("0840000001", true)]
    [InlineData("0970000001", true)]
    [InlineData("+243 991 234 567", true)]
    [InlineData("+33 6 12 34 56 78", false)]
    [InlineData("+254712345678", false)]
    [InlineData("12345", false)]
    [InlineData("", false)]
    public void Mobile_money_takes_Congolese_numbers_only(string input, bool drc) =>
        Assert.Equal(drc, PhoneNumbers.IsDrcNumber(input));

    [Fact]
    public void Every_country_in_the_list_gives_an_example_that_passes_its_own_check()
    {
        foreach (var rule in PhoneNumbers.Rules.Where(r => r.Example.Length > 0))
            Assert.True(PhoneNumbers.IsValid(rule.Example, rule.Country), $"{rule.Country}: {rule.Example}");
    }

    [Theory]
    [InlineData("jean.mbala@gmail.com")]
    [InlineData("dr.kabila+landadoc@hopital-ngaliema.cd")]
    [InlineData("élodie@exemple.fr")]
    [InlineData("a_b@sub.domain.co.uk")]
    public void Real_addresses_are_accepted(string email) => Assert.True(EmailAddresses.IsValid(email));

    [Theory]
    [InlineData("a@b")]                     // no top-level domain ([EmailAddress] lets this through)
    [InlineData("jean@gmail")]
    [InlineData("jean@gmail.c")]            // one-letter top-level domain
    [InlineData("jean@gmail.123")]          // digits for a top-level domain
    [InlineData("jean mbala@gmail.com")]    // space
    [InlineData("jean@@gmail.com")]
    [InlineData(".jean@gmail.com")]
    [InlineData("jean..mbala@gmail.com")]
    [InlineData("jean@-gmail.com")]
    [InlineData("")]
    public void Malformed_addresses_are_refused(string email) => Assert.False(EmailAddresses.IsValid(email));
}
