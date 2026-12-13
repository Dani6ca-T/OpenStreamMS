using System.Net;
using Microsoft.Extensions.Configuration;
using OpenStreamMS.Core.Helpers;

namespace OpenStreamMS.Tests;

public class PanelNetworkAccessTests
{
    static readonly Func<IPAddress, bool> NotOnLink = _ => false;

    [Theory]
    [InlineData("local", "local")]
    [InlineData(" LAN ", "lan")]
    [InlineData("Any", "any")]
    [InlineData("internet", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Parses_only_the_three_modes(string? value, string? expected) =>
        Assert.Equal(expected, PanelNetworkAccess.Parse(value));

    [Fact]
    public void A_missing_or_unknown_mode_means_local_networks()
    {
        // Las instalaciones anteriores no tienen PanelAccess en service.config.json.
        Assert.Equal("lan", PanelNetworkAccess.Normalize(null));
        Assert.Equal("lan", PanelNetworkAccess.Normalize("whatever"));
        Assert.Equal("lan", new ServiceConfig().PanelAccess);
    }

    [Fact]
    public void This_pc_only_listens_on_loopback()
    {
        Assert.Equal("http://127.0.0.1:5000", PanelNetworkAccess.ListenUrl("local", 5000));
        Assert.Equal("http://0.0.0.0:5000", PanelNetworkAccess.ListenUrl("lan", 5000));
        Assert.Equal("http://0.0.0.0:8080", PanelNetworkAccess.ListenUrl("any", 8080));
    }

    [Theory]
    [InlineData("local")]
    [InlineData("lan")]
    [InlineData("any")]
    public void This_pc_is_always_allowed(string mode)
    {
        // La bandeja, el HUD, los puestos y las sesiones llegan por loopback.
        Assert.True(PanelNetworkAccess.Allows(mode, IPAddress.Loopback, NotOnLink));
        Assert.True(PanelNetworkAccess.Allows(mode, IPAddress.IPv6Loopback, NotOnLink));
        Assert.True(PanelNetworkAccess.Allows(mode, IPAddress.Parse("127.0.0.1").MapToIPv6(), NotOnLink));
        Assert.True(PanelNetworkAccess.Allows(mode, null, NotOnLink));
    }

    [Theory]
    [InlineData("192.168.1.20")]
    [InlineData("10.4.0.7")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.254")]
    [InlineData("169.254.10.10")]
    [InlineData("100.64.0.1")]      // Tailscale
    [InlineData("100.127.255.254")]
    [InlineData("fe80::1")]
    [InlineData("fd12:3456::1")]
    public void Local_networks_let_private_addresses_in(string ip)
    {
        var a = IPAddress.Parse(ip);
        Assert.True(PanelNetworkAccess.Allows("lan", a, NotOnLink));
        Assert.True(PanelNetworkAccess.Allows("any", a, NotOnLink));
        Assert.False(PanelNetworkAccess.Allows("local", a, NotOnLink));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("100.128.0.1")]
    [InlineData("2001:db8::1")]
    public void Local_networks_keep_internet_addresses_out(string ip)
    {
        var a = IPAddress.Parse(ip);
        Assert.False(PanelNetworkAccess.Allows("lan", a, NotOnLink));
        Assert.True(PanelNetworkAccess.Allows("any", a, NotOnLink));
    }

    [Fact]
    public void A_public_address_on_the_same_segment_counts_as_local()
    {
        var neighbour = IPAddress.Parse("81.40.12.34");
        Assert.True(PanelNetworkAccess.Allows("lan", neighbour, a => a.Equals(neighbour)));
        Assert.False(PanelNetworkAccess.Allows("local", neighbour, a => a.Equals(neighbour)));
    }

    [Fact]
    public void Ipv4_mapped_addresses_are_checked_as_ipv4()
    {
        Assert.True(PanelNetworkAccess.Allows("lan", IPAddress.Parse("192.168.0.9").MapToIPv6(), NotOnLink));
        Assert.False(PanelNetworkAccess.Allows("lan", IPAddress.Parse("8.8.4.4").MapToIPv6(), NotOnLink));
    }

    [Fact]
    public void Tells_which_modes_keep_the_caller_in()
    {
        Assert.Equal(["local", "lan", "any"], PanelNetworkAccess.ModesAllowing(IPAddress.Loopback, NotOnLink));
        Assert.Equal(["lan", "any"], PanelNetworkAccess.ModesAllowing(IPAddress.Parse("192.168.1.30"), NotOnLink));
        Assert.Equal(["any"], PanelNetworkAccess.ModesAllowing(IPAddress.Parse("8.8.8.8"), NotOnLink));
    }

    [Theory]
    [InlineData("192.168.1.10", "192.168.1.200", 24, true)]
    [InlineData("192.168.1.10", "192.168.2.10", 24, false)]
    [InlineData("10.0.0.1", "10.0.0.130", 25, false)]
    [InlineData("10.0.0.1", "10.0.0.120", 25, true)]
    [InlineData("10.0.0.1", "10.0.0.1", 32, true)]
    public void Compares_prefixes_bit_by_bit(string x, string y, int prefix, bool same) =>
        Assert.Equal(same, PanelNetworkAccess.SamePrefix(IPAddress.Parse(x).GetAddressBytes(), IPAddress.Parse(y).GetAddressBytes(), prefix));

    [Fact]
    public void This_pc_only_opens_nothing_in_the_firewall() =>
        Assert.Empty(PanelNetworkAccess.FirewallAddArgs("local", 5000));

    [Fact]
    public void Local_networks_open_the_port_on_every_profile_but_only_to_local_addresses()
    {
        // Many home networks are "public" in Windows: limiting the rule to private and domain
        // profiles left the phone on the same wifi out.
        var args = PanelNetworkAccess.FirewallAddArgs("lan", 5000);
        Assert.NotEmpty(args);
        Assert.All(args, a =>
        {
            Assert.Contains("localport=5000", a);
            Assert.Contains("profile=any", a);
            Assert.Contains("remoteip=", a);
            Assert.Contains("192.168.0.0/16", a);
            Assert.DoesNotContain("private", a);
        });
        Assert.Contains("remoteip=localsubnet,", args[0]);
    }

    [Fact]
    public void Any_network_opens_the_port_on_every_profile()
    {
        var args = PanelNetworkAccess.FirewallAddArgs("any", 5000);
        Assert.Single(args);
        Assert.Contains("profile=any", args[0]);
        Assert.DoesNotContain("remoteip", args[0]);
        Assert.Contains($"name=\"{PanelNetworkAccess.FirewallRuleName}\"", args[0]);
    }

    [Fact]
    public void Changing_the_listen_address_reloads_kestrel_configuration()
    {
        var listen = new PanelListenAddress("http://127.0.0.1:5000");
        var config = new ConfigurationBuilder().Add(listen).Build();
        Assert.Equal("http://127.0.0.1:5000", config["Kestrel:Endpoints:Panel:Url"]);

        var token = config.GetReloadToken();
        listen.Set("http://127.0.0.1:5000");
        Assert.False(token.HasChanged);          // misma dirección: Kestrel no tiene que hacer nada

        listen.Set("http://0.0.0.0:5000");
        Assert.True(token.HasChanged);
        Assert.Equal("http://0.0.0.0:5000", config["Kestrel:Endpoints:Panel:Url"]);
    }
}
