using System.Net;
using CsLinux.Net;
using Xunit;

namespace CsLinux.Tests;

public sealed class NetRulesTests
{
    private static NetRules Rules(NetworkRule[] allow, NetworkRule[]? deny = null) => new(allow, deny ?? []);
    private static IPEndPoint At(string ip, int port) => new(IPAddress.Parse(ip), port);

    [Fact]
    public void NamesAndWildcards()
    {
        var r = Rules([new("example.com"), new("*.nuget.org"), new("api.*")]);
        Assert.Equal(Verdict.Allowed, r.NameVerdict("Example.COM."));
        Assert.Equal(Verdict.Allowed, r.NameVerdict("api.nuget.org"));
        Assert.Equal(Verdict.Unmatched, r.NameVerdict("nuget.org"));
        Assert.Equal(Verdict.Allowed, r.NameVerdict("api.local"));
        Assert.Equal(Verdict.Unmatched, r.NameVerdict("api.a.b"));
        Assert.Equal(Verdict.Unmatched, r.NameVerdict("other.com"));
    }

    [Fact]
    public void AddressesPortsAndPrivateAddresses()
    {
        var r = Rules([new("93.184.0.0/16", 80), new("example.com", 443), new("10.1.2.3") { AllowPrivateIP = true }, new("192.168.0.1")]);
        Assert.Equal(Verdict.Allowed, r.AddrVerdict([], At("93.184.216.34", 80)));
        Assert.Equal(Verdict.Unmatched, r.AddrVerdict([], At("93.184.216.34", 443)));
        // A name rule permits the addresses resolved for it.
        Assert.Equal(Verdict.Allowed, r.AddrVerdict(["example.com"], At("1.2.3.4", 443)));
        Assert.Equal(Verdict.Unmatched, r.AddrVerdict([], At("1.2.3.4", 443)));
        // Private addresses need AllowPrivateIP.
        Assert.Equal(Verdict.Allowed, r.AddrVerdict([], At("10.1.2.3", 22)));
        Assert.Equal(Verdict.Unmatched, r.AddrVerdict([], At("192.168.0.1", 22)));
        Assert.Equal(Verdict.Unmatched, Rules([NetworkRule.Any()]).AddrVerdict([], At("127.0.0.1", 80)));
    }

    [Fact]
    public void DenyWins()
    {
        var r = Rules([NetworkRule.Any()], [new("evil.example"), new("1.1.1.1", 53)]);
        Assert.Equal(Verdict.Denied, r.NameVerdict("evil.example"));
        Assert.Equal(Verdict.Denied, r.AddrVerdict(["evil.example"], At("8.8.8.8", 443)));
        Assert.Equal(Verdict.Denied, r.AddrVerdict([], At("1.1.1.1", 53)));
        Assert.Equal(Verdict.Allowed, r.AddrVerdict([], At("1.1.1.1", 443)));
        // A deny rule with ports does not hide the name.
        Assert.Equal(Verdict.Allowed, Rules([NetworkRule.Any()], [new("x.example", 25)]).NameVerdict("x.example"));
    }

    [Fact]
    public void BadPatternsAreRefused()
    {
        Assert.Throws<ArgumentException>(() => new NetworkRule(""));
        Assert.Throws<ArgumentException>(() => new NetworkRule("a.*.b"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkRule("a", 0));
    }
}
