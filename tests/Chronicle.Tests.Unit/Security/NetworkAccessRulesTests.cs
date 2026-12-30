using System.Net;
using Chronicle.Services.Security;
using Xunit;

namespace Chronicle.Tests.Unit.Security;

public class NetworkAccessRulesTests
{
    private static NetworkAccessRules Rules(string[] allowed, string[]? blocked = null, string[]? proxies = null) =>
        NetworkAccessRules.Compile(new NetworkAccessConfig(allowed, blocked ?? [], proxies ?? []),
            [IPNetwork.Parse("10.0.0.0/24"), IPNetwork.Parse("2001:db8:1::/64")], [IPAddress.Parse("10.0.0.162")],
            name => name == "dads-phone.lan" ? [IPAddress.Parse("10.0.0.77")] : []);

    [Theory]
    [InlineData("local", "10.0.0.5", "10.0.1.5")]
    [InlineData("local", "2001:db8:1::9", "2001:db8:2::9")]
    [InlineData("private", "192.168.5.5", "8.8.8.8")]
    [InlineData("any", "8.8.8.8", null)]
    [InlineData("*", "2001:db8::1", null)]
    [InlineData("203.0.113.7", "203.0.113.7", "203.0.113.8")]
    [InlineData("2001:db8::5", "2001:db8::5", "2001:db8::6")]
    [InlineData("192.168.1.0/24", "192.168.1.200", "192.168.2.1")]
    [InlineData("2001:db8:a::/48", "2001:db8:a:ffff::1", "2001:db8:b::1")]
    [InlineData("192.168.1.10-192.168.2.20", "192.168.2.1", "192.168.2.21")]
    [InlineData("192.168.1.10-20", "192.168.1.15", "192.168.1.21")]
    [InlineData("2001:db8::1-2001:db8::f", "2001:db8::a", "2001:db8::10")]
    [InlineData("192.168.*.*", "192.168.9.9", "192.169.0.1")]
    [InlineData("dads-phone.lan", "10.0.0.77", "10.0.0.78")]
    public void EachKindOfEntry_MatchesOnlyItsOwn(string entry, string inside, string? outside)
    {
        var rules = Rules([entry]);
        Assert.True(rules.IsAllowed(IPAddress.Parse(inside)));
        if (outside is not null) Assert.False(rules.IsAllowed(IPAddress.Parse(outside)));
    }

    [Fact]
    public void ABlockBeatsAnAllow_AndThisComputerIsAlwaysAllowed()
    {
        var rules = Rules(["local"], blocked: ["any"]);
        Assert.False(rules.IsAllowed(IPAddress.Parse("10.0.0.5")));
        Assert.True(rules.IsAllowed(IPAddress.Loopback));
        Assert.True(rules.IsAllowed(IPAddress.IPv6Loopback));
        Assert.True(rules.IsAllowed(IPAddress.Parse("::ffff:10.0.0.162")));
    }

    [Fact]
    public void AnEmptyAllowList_LeavesOnlyThisComputer() => Assert.False(Rules([]).IsAllowed(IPAddress.Parse("10.0.0.5")));

    [Theory]
    // Straight from a device: what it claims is ignored.
    [InlineData("203.0.113.9", "10.0.0.5", "203.0.113.9")]
    // Through the web server on this computer: its own entry counts, anything the caller added before it does not.
    [InlineData("::1", "10.0.0.5, 203.0.113.9", "203.0.113.9")]
    // Through a listed proxy and then the web server.
    [InlineData("127.0.0.1", "203.0.113.9, 10.0.0.161", "203.0.113.9")]
    [InlineData("10.0.0.161", "203.0.113.9:5123", "203.0.113.9")]
    [InlineData("127.0.0.1", "nonsense", "127.0.0.1")]
    public void ForwardedAddresses_AreBelievedOnlyFromThisComputerOrAListedProxy(string peer, string forwarded, string expected) =>
        Assert.Equal(IPAddress.Parse(expected), Rules(["local"], proxies: ["10.0.0.161"]).ClientAddress(IPAddress.Parse(peer), forwarded));

    [Theory]
    [InlineData("10.0.0.300")]
    [InlineData("10.0")]
    [InlineData("192.168.1.0/33")]
    [InlineData("192.168.1.20-10")]
    [InlineData("192.168.*")]
    [InlineData("bad name")]
    public void AMistypedEntry_IsReported(string entry) => Assert.NotNull(NetworkAccessRules.Problem(entry));

    [Fact]
    public void TheDefault_IsChroniclesOwnNetwork_AndPrivateAddressesInAContainer()
    {
        Assert.Equal(["local"], NetworkAccessConfig.Default(false).Allowed);
        Assert.Equal(["private"], NetworkAccessConfig.Default(true).Allowed);
    }
}
