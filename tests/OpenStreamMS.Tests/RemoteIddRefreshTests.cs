using OpenStreamMS.Core.Api;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public class RemoteIddRefreshTests
{
    const int Win11_24H2 = 26100;
    const int Win10_22H2 = 19045;

    [Theory]
    [InlineData(60, 1, 60)]      // como antes: la pantalla a los fps
    [InlineData(60, 2, 120)]
    [InlineData(60, 4, 240)]
    [InlineData(120, 4, 480)]
    [InlineData(144, 4, 288)]    // 576 pasa de 500: se baja a 2x
    [InlineData(240, 4, 480)]    // 960 no cabe; 2x sí
    [InlineData(300, 2, 300)]    // ningún múltiplo cabe: los fps
    [InlineData(500, 1, 500)]
    public void MultipliesTheSessionFps(int fps, int multiplier, int expectedHz) =>
        Assert.Equal(expectedHz, RdpSessionCreator.RemoteIddRefreshHz(fps, multiplier, 2160, Win11_24H2));

    [Theory]
    [InlineData(60, 4, 2160, 240)]    // 2160 x 240 = 518 kHz
    [InlineData(120, 4, 2160, 240)]   // 2160 x 480 pasa de 1 MHz (tope 462 Hz): 2x
    [InlineData(240, 2, 2160, 240)]   // 2160 x 480 tampoco: los fps
    [InlineData(120, 4, 1440, 480)]   // 1440 x 480 = 691 kHz
    [InlineData(240, 4, 1080, 480)]   // 1080 x 960 pasaría de 1 MHz y de 500 Hz: 2x
    public void BeforeWindows11_24H2TheLineRateStaysUnder1MHz(int fps, int multiplier, int height, int expectedHz) =>
        Assert.Equal(expectedHz, RdpSessionCreator.RemoteIddRefreshHz(fps, multiplier, height, Win10_22H2));

    [Fact]
    public void FromWindows11_24H2ThereIsNoLineRateLimit() =>
        Assert.Equal(480, RdpSessionCreator.RemoteIddRefreshHz(120, 4, 2160, Win11_24H2));

    [Fact]
    public void MultiplierOneKeepsTheSessionFpsEvenAboveTheLineRateLimit() =>
        Assert.Equal(500, RdpSessionCreator.RemoteIddRefreshHz(500, 1, 2160, Win10_22H2));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-3, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    [InlineData(4, 4)]
    [InlineData(8, 4)]
    public void MultiplierIsOneTwoOrFour(int value, int expected) =>
        Assert.Equal(expected, RdpRefreshMultipliers.Normalize(value));

    [Theory]
    [InlineData(60, RdpCompositionMode.Smooth, 0, 4)]       // sin RemoteIdd: como antes
    [InlineData(60, RdpCompositionMode.Smooth, 60, 4)]      // multiplicador 1: como antes
    [InlineData(60, RdpCompositionMode.Efficient, 60, 17)]  // multiplicador 1: como antes
    [InlineData(60, RdpCompositionMode.Smooth, 240, 4)]     // 250 Hz ya alcanza a 240
    [InlineData(60, RdpCompositionMode.Efficient, 240, 4)]  // la pantalla manda
    [InlineData(120, RdpCompositionMode.Smooth, 480, 2)]    // 500 Hz
    [InlineData(144, RdpCompositionMode.Smooth, 288, 3)]    // 333 Hz
    public void CompositionKeepsUpWithTheRemoteIddDisplay(int fps, RdpCompositionMode mode, int remoteIddHz, int expectedMs) =>
        Assert.Equal(expectedMs, RdpSessionCreator.CompositionIntervalMs(fps, mode, remoteIddHz));
}
