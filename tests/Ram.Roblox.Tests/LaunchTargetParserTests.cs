using Ram.Core;

namespace Ram.Roblox.Tests;

public sealed class LaunchTargetParserTests
{
    private static readonly string Job = "7d3f4f4e-1234-4abc-9def-123456789abc";

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("not a link", null)]
    [InlineData("0", null)]
    [InlineData("-1", null)]
    [InlineData("999999999999999999999999", null)]
    [InlineData("123", LaunchTargetKind.Place)]
    [InlineData(" https://www.roblox.com/games/123/Name ", LaunchTargetKind.Place)]
    [InlineData("http://roblox.com/games/123?privateServerLinkCode=LINK-1", LaunchTargetKind.PrivateServer)]
    [InlineData("www.roblox.com/games/123?gameInstanceId=7d3f4f4e-1234-4abc-9def-123456789abc", LaunchTargetKind.Server)]
    [InlineData("https://www.roblox.com/de/games/123/Name?gameId=7d3f4f4e-1234-4abc-9def-123456789abc", LaunchTargetKind.Server)]
    [InlineData("https://www.roblox.com/en-us/games/123/Name", LaunchTargetKind.Place)]
    [InlineData("https://www.roblox.com/games/start?placeId=123", LaunchTargetKind.Place)]
    [InlineData("https://www.roblox.com/games/start?placeId=123&linkCode=LINK-2", LaunchTargetKind.Place)]
    [InlineData("https://www.roblox.com/games/123/Name?next=https://example.com", LaunchTargetKind.Place)]
    [InlineData("https://www.roblox.com/games/start?placeId=123&gameInstanceId=7d3f4f4e-1234-4abc-9def-123456789abc", LaunchTargetKind.Server)]
    [InlineData("https://www.roblox.com/share?code=SHARE-1&type=Server", LaunchTargetKind.PrivateServer)]
    [InlineData("https://www.roblox.com/share-links?code=SHARE-2&type=Server", LaunchTargetKind.PrivateServer)]
    [InlineData("https://www.roblox.com/share?code=SHARE-1&type=User", null)]
    [InlineData("https://www.roblox.com/users/42/profile", LaunchTargetKind.FollowUser)]
    [InlineData("roblox://placeId=123", LaunchTargetKind.Place)]
    [InlineData("roblox://experiences/start?placeId=123&gameInstanceId=7d3f4f4e-1234-4abc-9def-123456789abc", LaunchTargetKind.Server)]
    [InlineData("roblox://experiences/start?placeId=123&linkCode=LINK-2", LaunchTargetKind.PrivateServer)]
    [InlineData("roblox://userId=42", LaunchTargetKind.FollowUser)]
    [InlineData("roblox-player:1+gameinfo:SECRET", null)]
    [InlineData("https://roblox.com.evil.example/games/123", null)]
    [InlineData("https://evilroblox.com/games/123", null)]
    [InlineData("https://www.roblox.com/games/999999999999999999999", null)]
    [InlineData("https://www.roblox.com/games/123?gameInstanceId=not-a-guid", LaunchTargetKind.Place)]
    [InlineData("https://www.roblox.com/games/start?placeId=0", null)]
    [InlineData("https://www.roblox.com/%", null)]
    [InlineData("https://www.roblox.com/foo/games/123", null)]
    public void ParsesSupportedLinksAndRejectsAnythingElse(
        string? text,
        LaunchTargetKind? expectedKind)
    {
        var result = new LaunchTargetParser().Parse(text);

        if (expectedKind is null)
        {
            Assert.Null(result);
            return;
        }

        Assert.NotNull(result);
        Assert.Equal(expectedKind, result!.Kind);
        if (expectedKind == LaunchTargetKind.Place || expectedKind == LaunchTargetKind.Server || expectedKind == LaunchTargetKind.PrivateServer)
            Assert.True(result.PlaceId > 0 || expectedKind == LaunchTargetKind.PrivateServer && text?.Contains("/share", StringComparison.OrdinalIgnoreCase) == true);
        if (expectedKind == LaunchTargetKind.Server)
            Assert.Equal(Job, result.JobId);
        if (expectedKind == LaunchTargetKind.FollowUser)
            Assert.Equal(42, result.FollowUserId);
    }

    [Fact]
    public void ParsesExactIdsCodesAndShareTargets()
    {
        var parser = new LaunchTargetParser();

        var place = parser.Parse("123");
        var oldPrivate = parser.Parse("https://www.roblox.com/games/123?privateServerLinkCode=LINK-1");
        var share = parser.Parse("https://www.roblox.com/share?code=SHARE-1&type=Server");
        var follow = parser.Parse("https://www.roblox.com/users/42/profile");
        var customPrivate = parser.Parse("roblox://experiences/start?placeId=123&linkCode=LINK-2");

        Assert.Equal(123, place!.PlaceId);
        Assert.Equal(LaunchTargetKind.PrivateServer, oldPrivate!.Kind);
        Assert.Equal("LINK-1", oldPrivate.LinkCode);
        Assert.Equal(123, oldPrivate.PlaceId);
        Assert.Equal("SHARE-1", share!.ShareCode);
        Assert.Equal(0, share.PlaceId);
        Assert.Equal(42, follow!.FollowUserId);
        Assert.Equal("LINK-2", customPrivate!.LinkCode);
    }

    [Fact]
    public void ValidJobUpgradesPlaceButInvalidJobRejectsInput()
    {
        var parser = new LaunchTargetParser();

        var server = parser.Parse("123", Job);
        var invalid = parser.Parse("123", "not-a-guid");

        Assert.Equal(LaunchTargetKind.Server, server!.Kind);
        Assert.Equal(123, server.PlaceId);
        Assert.Equal(Job, server.JobId);
        Assert.Null(invalid);
    }

    [Fact]
    public void PrivateServerLinkInJobIdIsParsedInstead()
    {
        var result = new LaunchTargetParser().Parse(
            "123",
            "https://www.roblox.com/games/456?privateServerLinkCode=LINK-9");

        Assert.NotNull(result);
        Assert.Equal(LaunchTargetKind.PrivateServer, result!.Kind);
        Assert.Equal(456, result.PlaceId);
        Assert.Equal("LINK-9", result.LinkCode);
    }
}
