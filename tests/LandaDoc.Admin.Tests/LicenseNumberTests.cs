using LandaDoc.Shared.Models;

namespace LandaDoc.Admin.Tests;

// A doctor's licence number is exactly 5 digits
public class LicenseNumberTests
{
    [Theory]
    [InlineData("12345")]
    [InlineData("01234")]
    [InlineData(" 54321 ")]
    public void Five_digits_are_accepted(string number) => Assert.True(LicenseNumbers.IsValid(number));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1234")]
    [InlineData("123456")]
    [InlineData("12a45")]
    [InlineData("12 45")]
    [InlineData("١٢٣٤٥")]   // digits, but not 0-9
    public void Anything_else_is_refused(string? number) => Assert.False(LicenseNumbers.IsValid(number));
}
