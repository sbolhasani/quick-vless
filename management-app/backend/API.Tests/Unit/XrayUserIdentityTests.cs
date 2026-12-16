using API.Models;
using API.Services.Xray;
using Xunit;

namespace API.Tests.Unit;

public sealed class XrayUserIdentityTests
{
    [Fact]
    public void RoundTripAndLegacy()
    {
        var user = new User { Id = Guid.NewGuid().ToString(), Secret = Guid.NewGuid().ToString(), Name = "test" };
        Assert.Equal(user.Secret, XrayUserIdentity.Encode(user, false));
        var email = XrayUserIdentity.Encode(user, true);
        Assert.True(XrayUserIdentity.TryParse(email, out var parsed));
        Assert.Equal(user.Id, parsed.UserId);
        Assert.Equal(user.Secret, parsed.Secret);
        Assert.Equal("default", parsed.ProfileId);
        Assert.False(XrayUserIdentity.TryParse(email + "@default", out _));
        Assert.False(XrayUserIdentity.TryParse(user.Secret, out _));
    }
}
