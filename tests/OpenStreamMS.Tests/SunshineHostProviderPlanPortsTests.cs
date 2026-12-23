using OpenStreamMS.Core.Api;
using OpenStreamMS.Services.Localization;
using OpenStreamMS.Services.StreamingHosts;
using OpenStreamMS.Services.StreamingHosts.Sunshine;

namespace OpenStreamMS.Tests;

/// <summary>
/// Contrato de <see cref="SunshineHostProvider.PlanPortsAsync"/>: comparte la validación de
/// <see cref="SunshinePorts"/>, rechaza solapes internos con el mensaje localizado y no exige
/// campos WebRTC cuando la instancia es solo Moonlight y vienen a cero.
/// </summary>
public sealed class SunshineHostProviderPlanPortsTests
{
    [Fact]
    public async Task PlanPortsRejectsAnInternalOverlapWithConfigurationFailedAndTheLocalizedMessage()
    {
        using var _ = RequestCulture.Set("en");
        var provider = new SunshineHostProvider();

        var result = await provider.PlanPortsAsync(new StreamingHostPortRequest(
            47989, StreamingHostProtocols.Both, WebRtcPort: 47990,
            WebRtcMediaPortMin: 40000, WebRtcMediaPortMax: 40019));

        Assert.False(result.IsSuccess);
        Assert.Equal(StreamingHostErrorCode.ConfigurationFailed, result.Error!.Code);
        Assert.Equal(
            "TCP 47990 (panel web de Sunshine) overlaps with TCP 47990 (señalización WebRTC) in the same session.",
            result.Error.Message);
    }

    [Fact]
    public async Task PlanPortsAcceptsMoonlightWithAllWebRtcFieldsAtZero()
    {
        using var _ = RequestCulture.Set("en");
        var provider = new SunshineHostProvider();

        var result = await provider.PlanPortsAsync(new StreamingHostPortRequest(
            47989, StreamingHostProtocols.Moonlight, 0, 0, 0));

        Assert.True(result.IsSuccess);
        Assert.Null(result.Error);
        var claims = result.Value!;
        Assert.DoesNotContain(claims, c => c.FromPort == 0 && c.ToPort == 0);
        Assert.Contains(claims, c => c.Transport == StreamingHostTransport.Tcp && c.FromPort == 47990 && c.ToPort == 47990);
        Assert.Contains(claims, c => c.Transport == StreamingHostTransport.Tcp && c.FromPort == 47984 && c.ToPort == 47984);
        Assert.Contains(claims, c => c.Transport == StreamingHostTransport.Udp && c.FromPort == 47998 && c.ToPort == 48002);
    }

    [Theory]
    [InlineData(80, 0, 0, "WebRTC port 80 is outside 1024-65535.")]
    [InlineData(8000, 1023, 40019, "WebRTC media range 1023-40019 is outside 1024-65535.")]
    [InlineData(8000, 40019, 40000, "WebRTC media range 40019-40000 is empty.")]
    public async Task PlanPortsRejectsANonZeroInvalidWebRtcFieldWhenOnlyMoonlightIsEnabled(
        int webrtcPort, int mediaMin, int mediaMax, string expectedMessage)
    {
        using var _ = RequestCulture.Set("en");
        var provider = new SunshineHostProvider();

        var result = await provider.PlanPortsAsync(new StreamingHostPortRequest(
            47989, StreamingHostProtocols.Moonlight, webrtcPort, mediaMin, mediaMax));

        Assert.False(result.IsSuccess);
        Assert.Equal(StreamingHostErrorCode.ConfigurationFailed, result.Error!.Code);
        Assert.Equal(expectedMessage, result.Error.Message);
    }

    [Theory]
    [InlineData(47989, StreamingHostProtocols.Both, 8000, 40000, 40019)]
    [InlineData(47989, StreamingHostProtocols.Moonlight, 0, 0, 0)]
    [InlineData(47989, StreamingHostProtocols.WebRtc, 8000, 40000, 40019)]
    [InlineData(47989, StreamingHostProtocols.None, 0, 0, 0)]
    [InlineData(1028, StreamingHostProtocols.Moonlight, 0, 0, 0)]
    [InlineData(65515, StreamingHostProtocols.Moonlight, 0, 0, 0)]
    [InlineData(47989, StreamingHostProtocols.Both, 47990, 40000, 40019)]
    [InlineData(47989, StreamingHostProtocols.Both, 8000, 47998, 48017)]
    [InlineData(47989, StreamingHostProtocols.Both, 8000, 0, 0)]
    [InlineData(47989, StreamingHostProtocols.Both, 8000, 40019, 40000)]
    [InlineData(47989, StreamingHostProtocols.Moonlight, 80, 0, 0)]
    [InlineData(47989, StreamingHostProtocols.Moonlight, 8000, 1023, 40019)]
    public async Task PlanPortsAcceptsExactlyWhatSunshinePortsValidateAccepts(
        int basePort, StreamingHostProtocols protocols, int webrtcPort, int mediaMin, int mediaMax)
    {
        using var _ = RequestCulture.Set("en");
        var provider = new SunshineHostProvider();
        var request = new StreamingHostPortRequest(basePort, protocols, webrtcPort, mediaMin, mediaMax);

        var result = await provider.PlanPortsAsync(request);
        var expectedError = SunshinePorts.Validate(
            basePort,
            protocols.HasFlag(StreamingHostProtocols.Moonlight),
            protocols.HasFlag(StreamingHostProtocols.WebRtc),
            webrtcPort, mediaMin, mediaMax);

        Assert.Equal(expectedError is null, result.IsSuccess);
        if (expectedError is not null)
        {
            Assert.Equal(StreamingHostErrorCode.ConfigurationFailed, result.Error!.Code);
            Assert.Equal(expectedError, result.Error.Message);
            return;
        }

        var expectedClaims = SunshinePorts.Claims(
            basePort,
            protocols.HasFlag(StreamingHostProtocols.Moonlight),
            protocols.HasFlag(StreamingHostProtocols.WebRtc),
            webrtcPort, mediaMin, mediaMax);
        var actualClaims = result.Value!;
        Assert.Equal(expectedClaims.Count, actualClaims.Count);
        for (int i = 0; i < expectedClaims.Count; i++)
        {
            Assert.Equal(
                expectedClaims[i].Transport == "UDP" ? StreamingHostTransport.Udp : StreamingHostTransport.Tcp,
                actualClaims[i].Transport);
            Assert.Equal(expectedClaims[i].Range.From, actualClaims[i].FromPort);
            Assert.Equal(expectedClaims[i].Range.To, actualClaims[i].ToPort);
            Assert.Equal(expectedClaims[i].Purpose, actualClaims[i].Purpose);
        }
    }
}
