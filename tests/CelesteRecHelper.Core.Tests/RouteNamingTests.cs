using CelesteRecHelper.Core.Models;

namespace CelesteRecHelper.Core.Tests;

public sealed class RouteNamingTests
{
    [Fact]
    public void NamesExposeChapterModeAndLocalStartTime()
    {
        var route = new RouteManifest
        {
            SaveSlot = 1, MapSid = "Celeste/1-ForsakenCity", MapName = "遗忘之城",
            CreatedAtUtc = new DateTimeOffset(2026, 11, 20, 12, 38, 40, 846, TimeSpan.Zero)
        };

        var name = RouteNaming.RouteStem(route);

        Assert.Matches("^遗忘之城_1A_[0-9]{8}-[0-9]{6}-[0-9]{3}$", name);
        Assert.Equal("1A", RouteNaming.MapCode(route.MapSid, route.AreaMode));
        Assert.Equal("1C", RouteNaming.MapCode(route.MapSid, 2));
        Assert.NotEqual(name, RouteNaming.RouteStem(route.MapName, route.MapSid, 2, route.CreatedAtUtc));
    }

    [Fact]
    public void InvalidFileNameCharactersAreReplaced()
    {
        Assert.Equal("map_name", RouteNaming.SafeName("map:name"));
        Assert.Equal("map", RouteNaming.SafeName("..."));
    }
}
