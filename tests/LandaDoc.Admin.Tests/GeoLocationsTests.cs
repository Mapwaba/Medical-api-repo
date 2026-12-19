using LandaDoc.Shared.Models;

namespace LandaDoc.Admin.Tests;

public class GeoLocationsTests
{
    private static readonly GeoPoint Kinshasa = new(-4.325, 15.322);

    [Fact]
    public void Measures_the_distance_between_two_towns() =>
        Assert.InRange(GeoLocations.DistanceKm(Kinshasa, new GeoPoint(-11.664, 27.479)), 1550, 1580);

    [Theory]
    [InlineData("Mbuji Mayi")]
    [InlineData("mbuji-mayi")]
    [InlineData("  MBUJI-MAYI ")]
    public void Finds_a_town_however_it_was_typed(string city) =>
        Assert.Equal(new GeoPoint(-6.136, 23.590), GeoLocations.TownCentre(city));

    [Fact]
    public void Finds_a_known_town_among_several_words()
    {
        Assert.Equal(Kinshasa, GeoLocations.TownCentre("Kinshasa/Gombe"));
        Assert.Equal(new GeoPoint(0.491, 29.473), GeoLocations.TownCentre("Bèni"));
        Assert.Null(GeoLocations.TownCentre("Nowhere"));
    }

    [Fact]
    public void An_establishment_on_the_map_beats_a_town_centre_that_is_about_as_close()
    {
        var pinned = GeoLocations.DistanceTo(Kinshasa, -4.40, 15.40, "Kinshasa")!.Value;
        var townOnly = GeoLocations.DistanceTo(Kinshasa, null, null, "Kinshasa")!.Value;

        Assert.True(pinned.Exact);
        Assert.False(townOnly.Exact);
        Assert.True(townOnly.InSameTown);
        Assert.True(pinned.RankKm < townOnly.RankKm);
    }

    [Fact]
    public void No_position_and_an_unknown_town_gives_no_distance() =>
        Assert.Null(GeoLocations.DistanceTo(Kinshasa, null, null, "Nowhere"));

    [Theory]
    [InlineData("-4.325, 15.322", -4.325, 15.322)]
    [InlineData("-4.325,15.322", -4.325, 15.322)]
    [InlineData("https://www.google.com/maps/@-4.3251,15.3222,17z", -4.3251, 15.3222)]
    [InlineData("https://www.google.com/maps?q=-4.3251%2C15.3222", -4.3251, 15.3222)]
    public void Reads_coordinates_and_map_links(string text, double latitude, double longitude)
    {
        Assert.True(GeoLocations.TryParse(text, out var point));
        Assert.Equal(new GeoPoint(latitude, longitude), point);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Gombe, Kinshasa")]
    [InlineData("https://maps.app.goo.gl/abc123")]
    [InlineData("95.5, 15.3")]
    [InlineData("0.0, 0.0")]
    public void Refuses_what_is_not_a_position(string text) =>
        Assert.False(GeoLocations.TryParse(text, out _));

    [Fact]
    public void A_position_needs_both_numbers()
    {
        Assert.True(GeoLocations.IsValid(-4.3, 15.3));
        Assert.False(GeoLocations.IsValid(-4.3, null));
        Assert.False(GeoLocations.IsValid(0, 0));
    }

    [Fact]
    public void Formats_with_a_dot_whatever_the_language() =>
        Assert.Equal("-4.325, 15.322", GeoLocations.Format(Kinshasa));
}
