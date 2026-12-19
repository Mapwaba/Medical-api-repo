using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LandaDoc.Shared.Models;

public readonly record struct GeoPoint(double Latitude, double Longitude);

// How far a patient is from an establishment. Exact: the establishment has its own position on
// the map; otherwise Km is measured to the centre of its town and only gives the rough idea.
public readonly record struct ClinicDistance(double Km, bool Exact)
{
    // Inside this distance of a town's centre, a place we only know the town of could be anywhere
    public const double TownRadiusKm = 25;

    public bool InSameTown => !Exact && Km < TownRadiusKm;

    // For sorting: a place we only know the town of never beats one known to be closer than the
    // town is wide
    public double RankKm => Exact ? Km : Math.Max(Km, TownRadiusKm);
}

// Positions and distances for "doctors near me". The patient's position stays on their device:
// the web and mobile apps measure the distances themselves (see geo.dart for the mobile copy).
public static partial class GeoLocations
{
    public static bool IsValid(double? latitude, double? longitude) =>
        latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180
        && !(latitude == 0 && longitude == 0);   // what an empty position reads as

    // Great-circle distance (haversine)
    public static double DistanceKm(GeoPoint a, GeoPoint b)
    {
        static double Rad(double degrees) => degrees * Math.PI / 180;
        var dLat = Rad(b.Latitude - a.Latitude);
        var dLng = Rad(b.Longitude - a.Longitude);
        var h = Math.Pow(Math.Sin(dLat / 2), 2)
            + Math.Cos(Rad(a.Latitude)) * Math.Cos(Rad(b.Latitude)) * Math.Pow(Math.Sin(dLng / 2), 2);
        return 2 * 6371 * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    // The establishment's own position, else the centre of its town; null when neither is known
    public static ClinicDistance? DistanceTo(GeoPoint from, double? latitude, double? longitude, string? city)
    {
        if (IsValid(latitude, longitude))
            return new ClinicDistance(DistanceKm(from, new GeoPoint(latitude!.Value, longitude!.Value)), true);
        return TownCentre(city) is { } centre ? new ClinicDistance(DistanceKm(from, centre), false) : null;
    }

    // Reads "-4.32, 15.31" or a Google Maps link ("…/@-4.32,15.31,17z", "…?q=-4.32,15.31")
    public static bool TryParse(string? text, out GeoPoint point)
    {
        point = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var match = PairOfNumbers().Match(text.Trim());
        if (!match.Success) return false;
        var latitude = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var longitude = double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        if (!IsValid(latitude, longitude)) return false;
        point = new GeoPoint(latitude, longitude);
        return true;
    }

    public static string Format(GeoPoint point) =>
        string.Create(CultureInfo.InvariantCulture, $"{point.Latitude:0.######}, {point.Longitude:0.######}");

    // The town centre for a town typed by a doctor or admin ("Mbuji Mayi", "mbuji-mayi", "Kinshasa/Gombe")
    public static GeoPoint? TownCentre(string? city)
    {
        if (string.IsNullOrWhiteSpace(city)) return null;
        var key = TownKey(city);
        if (Towns.TryGetValue(key, out var exact)) return exact;
        // "Kinshasa Gombe", "Ville de Goma": a known town among the words
        foreach (var word in key.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (Towns.TryGetValue(word, out var found)) return found;
        return null;
    }

    private static string TownKey(string city)
    {
        var decomposed = city.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var letters = decomposed
            .Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            .Select(ch => char.IsLetter(ch) ? ch : ' ');
        return string.Join(' ', new string(letters.ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    // Two decimal numbers with a comma between: the first such pair is the position
    [GeneratedRegex(@"(?<![\d.])(-?\d{1,2}\.\d+)\s*(?:,|%2C)\s*(-?\d{1,3}\.\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex PairOfNumbers();

    // Main towns of the DRC, so patients get a useful order before establishments have their own
    // position on the map. Keep in step with geo.dart.
    private static readonly Dictionary<string, GeoPoint> Towns = new()
    {
        ["kinshasa"] = new(-4.325, 15.322),
        ["lubumbashi"] = new(-11.664, 27.479),
        ["mbuji mayi"] = new(-6.136, 23.590),
        ["kananga"] = new(-5.896, 22.417),
        ["kisangani"] = new(0.515, 25.191),
        ["bukavu"] = new(-2.508, 28.860),
        ["goma"] = new(-1.679, 29.222),
        ["tshikapa"] = new(-6.416, 20.800),
        ["likasi"] = new(-10.981, 26.733),
        ["kolwezi"] = new(-10.716, 25.472),
        ["matadi"] = new(-5.838, 13.463),
        ["boma"] = new(-5.853, 13.053),
        ["muanda"] = new(-5.933, 12.350),
        ["moanda"] = new(-5.933, 12.350),
        ["mbanza ngungu"] = new(-5.250, 14.867),
        ["mbandaka"] = new(0.048, 18.256),
        ["kikwit"] = new(-5.041, 18.816),
        ["bandundu"] = new(-3.317, 17.383),
        ["kenge"] = new(-4.806, 16.900),
        ["inongo"] = new(-1.950, 18.267),
        ["uvira"] = new(-3.395, 29.138),
        ["butembo"] = new(0.128, 29.291),
        ["beni"] = new(0.491, 29.473),
        ["bunia"] = new(1.566, 30.252),
        ["kalemie"] = new(-5.947, 29.194),
        ["kindu"] = new(-2.950, 25.923),
        ["gemena"] = new(3.257, 19.772),
        ["isiro"] = new(2.774, 27.616),
        ["buta"] = new(2.786, 24.730),
        ["mwene ditu"] = new(-7.000, 23.450),
        ["kabinda"] = new(-6.138, 24.482),
        ["kamina"] = new(-8.738, 24.990),
        ["lisala"] = new(2.150, 21.517),
        ["bumba"] = new(2.183, 22.467),
        ["gbadolite"] = new(4.283, 21.017),
        ["zongo"] = new(4.343, 18.594),
        ["lodja"] = new(-3.521, 23.597),
        ["boende"] = new(-0.217, 20.867),
        ["kipushi"] = new(-11.760, 27.250),
    };
}
