using System.Globalization;

namespace CelesteRecHelper.Core.Models;

/// <summary>Human-readable names for routes and their media. GUIDs remain the internal stable keys.</summary>
public static class RouteNaming
{
    public static string RouteStem(RouteManifest route) =>
        RouteStem(route.MapName, route.MapSid, route.AreaMode, route.CreatedAtUtc);

    public static string RouteStem(string mapName, string mapSid, int areaMode, DateTimeOffset createdAtUtc)
    {
        var map = SafeName(mapName);
        var mode = MapCode(mapSid, areaMode);
        var time = createdAtUtc.Year < 2000 ? "unknown-time" :
            createdAtUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        return $"{map}_{mode}_{time}";
    }

    public static string DisplayName(RouteManifest route) => RouteStem(route);

    public static string MapCode(string mapSid, int areaMode)
    {
        var sid = (mapSid ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "map";
        var separator = sid.IndexOf('-');
        var chapter = separator > 0 ? sid[..separator] : sid;
        var mode = areaMode switch
        {
            0 => "A",
            1 => "B",
            2 => "C",
            _ => $"M{areaMode}"
        };
        return SafeName(chapter) + mode;
    }

    public static string SafeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string((value ?? string.Empty).Select(character =>
            invalid.Contains(character) || char.IsControl(character) ? '_' : character).ToArray()).Trim().TrimEnd('.', ' ');
        return string.IsNullOrWhiteSpace(safe) ? "map" : safe;
    }
}