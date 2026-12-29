using Ram.Core;

namespace Ram.Roblox.Tests;

public sealed class LaunchUriBuilderTests
{
    private const string Ticket = "TICKET-123";

    [Fact]
    public void NullTargetBuildsHomeUri()
    {
        var result = new LaunchUriBuilder(new RobloxConfig()).Build(Ticket, null, 123, 456);

        Assert.StartsWith("roblox-player:1+launchmode:app", result);
        Assert.Contains("gameinfo:TICKET-123", result);
        Assert.Contains("launchtime:456", result);
        Assert.Contains("browsertrackerid:123", result);
        Assert.DoesNotContain("placelauncherurl", result);
    }

    [Fact]
    public void PlaceServerPrivateAndFollowTargetsBuildEscapedLauncherUrls()
    {
        var builder = new LaunchUriBuilder(new RobloxConfig());
        var job = "7d3f4f4e-1234-4abc-9def-123456789abc";

        var place = DecodeLauncher(builder.Build(Ticket, new LaunchTarget { Kind = LaunchTargetKind.Place, PlaceId = 123 }, 123, 456));
        var server = DecodeLauncher(builder.Build(Ticket, new LaunchTarget { Kind = LaunchTargetKind.Server, PlaceId = 123, JobId = job }, 123, 456));
        var privateServer = DecodeLauncher(builder.Build(Ticket, new LaunchTarget { Kind = LaunchTargetKind.PrivateServer, PlaceId = 123, LinkCode = "A/B" }, 123, 456));
        var follow = DecodeLauncher(builder.Build(Ticket, new LaunchTarget { Kind = LaunchTargetKind.FollowUser, FollowUserId = 42 }, 123, 456));

        Assert.Contains("placeId=123", place);
        Assert.Contains("gameId=" + job, server);
        Assert.Contains("placeId=123", server);
        Assert.Contains("accessCode=", privateServer);
        Assert.Contains("linkCode=A%2FB", privateServer);
        Assert.Contains("userId=42", follow);
    }

    [Theory]
    [InlineData("bad ticket")]
    [InlineData("bad\"ticket")]
    [InlineData("bad'ticket")]
    [InlineData("bad+ticket")]
    public void UnsafeTicketIsRejectedWithoutBeingIncludedInError(string ticket)
    {
        var error = Assert.Throws<RamException>(() => new LaunchUriBuilder(new RobloxConfig()).Build(ticket, null, 1, 2));

        Assert.Equal(ErrorCode.RobloxChanged, error.Code);
        Assert.DoesNotContain(ticket, error.Message + error.Hint);
    }

    [Fact]
    public void MissingTargetDataAndEmptyTicketAreInvalidTargets()
    {
        var builder = new LaunchUriBuilder(new RobloxConfig());
        var targets = new[]
        {
            new LaunchTarget { Kind = LaunchTargetKind.Place, PlaceId = 0 },
            new LaunchTarget { Kind = LaunchTargetKind.Server, PlaceId = 123 },
            new LaunchTarget { Kind = LaunchTargetKind.PrivateServer, PlaceId = 123, ShareCode = "SHARE-1" },
            new LaunchTarget { Kind = LaunchTargetKind.FollowUser },
        };

        foreach (var target in targets)
        {
            var error = Assert.Throws<RamException>(() => builder.Build(Ticket, target, 1, 2));
            Assert.Equal(ErrorCode.InvalidTarget, error.Code);
        }
        var emptyTicket = Assert.Throws<RamException>(() => builder.Build("", null, 1, 2));
        Assert.Equal(ErrorCode.InvalidTarget, emptyTicket.Code);
    }

    private static string DecodeLauncher(string startUri)
    {
        const string marker = "+placelauncherurl:";
        var start = startUri.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0);
        var value = startUri[(start + marker.Length)..];
        var end = value.IndexOf('+', StringComparison.Ordinal);
        if (end >= 0)
            value = value[..end];
        return Uri.UnescapeDataString(value);
    }
}
