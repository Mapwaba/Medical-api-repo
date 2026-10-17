namespace LandaDoc.Shared.Security;

// Which websites may call the services from a browser (CORS). Cors:AllowedOrigins comes from
// each deploy's settings; the landadoc.fr sites are always added on top, so a service whose
// settings miss them (Render services don't all share one settings group) still serves them.
public static class FrontendOrigins
{
    public static readonly string[] Live =
    {
        "https://www.landadoc.fr",
        "https://landadoc.fr",
        "https://doctor.landadoc.fr",
        "https://admin.landadoc.fr",
    };

    static readonly string[] LocalDefaults = { "http://localhost:5299", "http://localhost:5003", "http://localhost:5500" };

    public static string[] With(string[]? configured) =>
        (configured ?? LocalDefaults).Concat(Live).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}
