using OpenStreamMS.Core.Api;
using OpenStreamMS.Services.Localization;

namespace OpenStreamMS.Tests;

/// <summary>
/// Caracterizacion del reparto de puertos tal como estaba antes de pasar los reclamos por el
/// proveedor: rangos, solapes internos, conflictos entre sesiones y sugerencias.
/// </summary>
public sealed class SunshinePortsTests
{
    private static StreamSession Session(int basePort = 47989, StreamProtocol protocol = StreamProtocol.Both, string name = "Sala") => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        SunshineStreamPort = basePort,
        StreamProtocol = protocol,
    };

    [Fact]
    public void ValidateAcceptsTheDefaultPorts()
    {
        using var _ = RequestCulture.Set("en");
        Assert.Null(SunshinePorts.Validate(Session()));
    }

    [Theory]
    [InlineData(1028, "Moonlight port 1028 puts its range (1023-1049) outside 1024-65535.")]
    [InlineData(65515, "Moonlight port 65515 puts its range (65510-65536) outside 1024-65535.")]
    public void ValidateRejectsABasePortWhoseRangeFallsOutside(int port, string expected)
    {
        using var _ = RequestCulture.Set("en");
        Assert.Equal(expected, SunshinePorts.Validate(Session(port)));
    }

    [Fact]
    public void ValidateRejectsAnOutOfRangeWebRtcPort()
    {
        using var _ = RequestCulture.Set("en");
        var session = Session();
        session.WebRtcPort = 1023;

        Assert.Equal("WebRTC port 1023 is outside 1024-65535.", SunshinePorts.Validate(session));
    }

    [Fact]
    public void ValidateRejectsAnOutOfRangeWebRtcMediaRange()
    {
        using var _ = RequestCulture.Set("en");
        var session = Session();
        session.WebRtcMediaPortMin = 1023;

        Assert.Equal("WebRTC media range 1023-40019 is outside 1024-65535.", SunshinePorts.Validate(session));
    }

    [Fact]
    public void ValidateRejectsAnEmptyWebRtcMediaRange()
    {
        using var _ = RequestCulture.Set("en");
        var session = Session();
        session.WebRtcMediaPortMin = 40019;
        session.WebRtcMediaPortMax = 40000;

        Assert.Equal("WebRTC media range 40019-40000 is empty.", SunshinePorts.Validate(session));
    }

    [Fact]
    public void ValidateRejectsWebRtcSignalingOverlappingThePanel()
    {
        using var _ = RequestCulture.Set("en");
        var session = Session();
        session.WebRtcPort = 47990;

        Assert.Equal(
            "TCP 47990 (panel web de Sunshine) overlaps with TCP 47990 (señalización WebRTC) in the same session.",
            SunshinePorts.Validate(session));
    }

    [Fact]
    public void ValidateRejectsWebRtcMediaOverlappingMoonlightUdp()
    {
        using var _ = RequestCulture.Set("en");
        var session = Session();
        session.WebRtcMediaPortMin = 47998;
        session.WebRtcMediaPortMax = 48017;

        Assert.Equal(
            "UDP 47998-48002 (Moonlight vídeo/audio/control) overlaps with UDP 47998-48017 (media WebRTC) in the same session.",
            SunshinePorts.Validate(session));
    }

    [Fact]
    public void ValidateStillChecksNonZeroWebRtcFieldsWhenOnlyMoonlightIsEnabled()
    {
        using var _ = RequestCulture.Set("en");
        var session = Session(protocol: StreamProtocol.Moonlight);
        session.WebRtcPort = 80;

        Assert.Equal("WebRTC port 80 is outside 1024-65535.", SunshinePorts.Validate(session));
    }

    [Fact]
    public void FindConflictSkipsTheSameSessionById()
    {
        using var _ = RequestCulture.Set("en");
        var session = Session();
        var same = Session();
        same.Id = session.Id;

        Assert.Null(SunshinePorts.FindConflict(session, [same]));
    }

    [Fact]
    public void FindConflictReportsTheOtherSessionAndBothOverlappingClaims()
    {
        using var _ = RequestCulture.Set("en");
        var session = Session();
        var other = Session(name: "Sala 2");

        Assert.Equal(
            "TCP 47990 (panel web de Sunshine) conflicts with session 'Sala 2' (TCP 47990 (panel web de Sunshine)).",
            SunshinePorts.FindConflict(session, [other]));
    }

    [Fact]
    public void FindConflictCountsStoppedSessions()
    {
        using var _ = RequestCulture.Set("en");
        var session = Session();
        var stopped = Session(name: "Sala parada");
        stopped.State = SessionState.Stopped;

        Assert.Contains("Sala parada", SunshinePorts.FindConflict(session, [stopped]));
    }

    [Fact]
    public void SuggestReturnsTheDefaultPortsWhenNothingExists()
    {
        var suggested = SunshinePorts.Suggest([]);

        Assert.Equal(47989, suggested.SunshineStreamPort);
        Assert.Equal(8000, suggested.WebRtcPort);
        Assert.Equal(40000, suggested.WebRtcMediaPortMin);
        Assert.Equal(40019, suggested.WebRtcMediaPortMax);
    }

    [Fact]
    public void SuggestMovesToTheNextBaseAndNextMediaBlock()
    {
        var existing = Session();

        var suggested = SunshinePorts.Suggest([existing]);

        Assert.Equal(48089, suggested.SunshineStreamPort);
        Assert.Equal(8001, suggested.WebRtcPort);
        Assert.Equal(40020, suggested.WebRtcMediaPortMin);
        Assert.Equal(40039, suggested.WebRtcMediaPortMax);
    }

    [Fact]
    public void SuggestCountsStoppedSessions()
    {
        var stopped = Session();
        stopped.State = SessionState.Stopped;

        var suggested = SunshinePorts.Suggest([stopped]);

        Assert.Equal(48089, suggested.SunshineStreamPort);
        Assert.Equal(8001, suggested.WebRtcPort);
        Assert.Equal(40020, suggested.WebRtcMediaPortMin);
        Assert.Equal(40039, suggested.WebRtcMediaPortMax);
    }
}
