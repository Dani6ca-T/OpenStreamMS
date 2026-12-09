using OpenStreamMS.Core.Api;
using OpenStreamMS.Services.StreamingHosts;
using OpenStreamMS.Services.StreamingHosts.Sunshine;

namespace OpenStreamMS.Tests;

/// <summary>
/// El contrato del proveedor (paso 2 de la discusión #71) tiene que decir la verdad sobre el host:
/// puertos que ocupa, identidad del proceso y qué significa "está arriba".
/// </summary>
public sealed class StreamingHostContractTests
{
    private static StreamSession Session(int basePort = 47989, StreamProtocol protocol = StreamProtocol.Both) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Sala",
        SunshineStreamPort = basePort,
        StreamProtocol = protocol,
        WebRtcPort = 8000,
        WebRtcMediaPortMin = 40000,
        WebRtcMediaPortMax = 40019,
    };

    [Fact]
    public void PortClaimsForASessionMatchTheSessionlessOverload()
    {
        var session = Session();
        var fromSession = SunshinePorts.Claims(session);
        var loose = SunshinePorts.Claims(
            session.SunshineStreamPort, session.MoonlightEnabled, session.WebRtcEnabled,
            session.WebRtcPort, session.WebRtcMediaPortMin, session.WebRtcMediaPortMax);

        Assert.Equal(fromSession.Count, loose.Count);
        for (int i = 0; i < fromSession.Count; i++)
        {
            Assert.Equal(fromSession[i].Transport, loose[i].Transport);
            Assert.Equal(fromSession[i].Range, loose[i].Range);
        }
    }

    [Fact]
    public async Task ProviderPlansTheSamePortsTheCoreWouldClaim()
    {
        var provider = new SunshineHostProvider();
        var result = await provider.PlanPortsAsync(new StreamingHostPortRequest(
            47989, StreamingHostProtocols.Both, 8000, 40000, 40019));

        Assert.True(result.IsSuccess);
        var claims = result.Value!;

        // El panel web escucha siempre, sea cual sea el protocolo.
        Assert.Contains(claims, c => c.FromPort == 47990 && c.ToPort == 47990);
        Assert.Contains(claims, c => c.Transport == StreamingHostTransport.Tcp && c.FromPort == 47984);
        Assert.Contains(claims, c => c.Transport == StreamingHostTransport.Udp && c.FromPort == 40000);
    }

    [Fact]
    public async Task ProviderRejectsAPortRangeSunshineCannotUse()
    {
        var provider = new SunshineHostProvider();
        var result = await provider.PlanPortsAsync(new StreamingHostPortRequest(1000, StreamingHostProtocols.Moonlight));

        Assert.False(result.IsSuccess);
        Assert.Equal(StreamingHostErrorCode.ConfigurationFailed, result.Error!.Code);
    }

    [Fact]
    public void ProcessIdentityTellsARecycledPidFromTheOriginal()
    {
        var start = DateTimeOffset.UtcNow;
        var identity = new ProcessIdentity(4242, start);

        Assert.True(identity.Matches(4242, start));
        // Mismo PID, otro arranque: es otro proceso.
        Assert.False(identity.Matches(4242, start.AddSeconds(1)));
        Assert.False(identity.Matches(4243, start));
    }

    [Fact]
    public void MappingKeepsProtocolsAndPortsOfTheSession()
    {
        var session = Session(48100, StreamProtocol.Moonlight);
        session.SunshineName = "Sala 1";
        session.GamepadType = "x360";

        var cfg = SunshineHostMapping.ToConfiguration(session);

        Assert.Equal(StreamingHostProtocols.Moonlight, cfg.Protocols);
        Assert.Equal(48100, cfg.BasePort);
        Assert.Equal("Sala 1", cfg.PublishedName);
        Assert.Equal("x360", cfg.Options[SunshineHostProvider.OptionGamepad]);
    }

    [Fact]
    public void CompatibilityRejectsAProviderThatSpeaksAnotherMajorVersion()
    {
        var info = new StreamingHostProviderInfo
        {
            ProviderId = "prueba",
            DisplayName = "Prueba",
            ProviderVersion = "1.0.0",
            CoreApi = new CoreApiRange("1.0", "1.x"),
        };

        Assert.Null(StreamingHostCompatibility.Check(info, "1.4"));
        Assert.NotNull(StreamingHostCompatibility.Check(info, "2.0"));
    }
}
