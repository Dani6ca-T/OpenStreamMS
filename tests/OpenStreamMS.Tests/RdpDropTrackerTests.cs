using OpenStreamMS.Core.Api;
using Xunit;

namespace OpenStreamMS.Tests;

/// <summary>
/// Issue #80: en Windows 10, parar una sesión cortaba la conexión RDP de otra; la sesión de
/// Windows seguía viva pero desconectada y nadie la volvía a conectar.
/// </summary>
public sealed class RdpDropTrackerTests
{
    private static readonly DateTime T0 = new(2026, 12, 3, 9, 24, 27, DateTimeKind.Utc);
    private static DateTime At(double seconds) => T0.AddSeconds(seconds);

    [Fact]
    public void ConnectedSessionsAreLeftAlone()
    {
        var t = new RdpDropTracker();
        var id = Guid.NewGuid();
        for (int i = 0; i < 10; i++)
            Assert.False(t.Observe(id, disconnected: false, At(i * 5)).Reconnect);
    }

    [Fact]
    public void WaitsForTheGraceBeforeReconnecting()
    {
        var t = new RdpDropTracker();
        var id = Guid.NewGuid();
        Assert.False(t.Observe(id, true, At(0)).Reconnect);     // primera vez: puede ser una reconexión normal
        Assert.False(t.Observe(id, true, At(3)).Reconnect);
        var d = t.Observe(id, true, At(5));                      // siguiente pasada de la vigilancia
        Assert.True(d.Reconnect);
        Assert.Equal(1, d.Attempt);
    }

    [Fact]
    public void AShortDisconnectIsNotAReconnect()
    {
        var t = new RdpDropTracker();
        var id = Guid.NewGuid();
        Assert.False(t.Observe(id, true, At(0)).Reconnect);
        Assert.False(t.Observe(id, false, At(5)).Reconnect);    // ya volvió a conectarse
        Assert.False(t.Observe(id, true, At(10)).Reconnect);    // nueva caída: empieza de cero
        Assert.True(t.Observe(id, true, At(15)).Reconnect);
    }

    [Fact]
    public void FailedAttemptsBackOff()
    {
        var t = new RdpDropTracker();
        var id = Guid.NewGuid();
        t.Observe(id, true, At(0));
        Assert.True(t.Observe(id, true, At(5)).Reconnect);       // intento 1
        Assert.False(t.Observe(id, true, At(15)).Reconnect);     // espera 15 s
        var second = t.Observe(id, true, At(20));
        Assert.True(second.Reconnect);
        Assert.Equal(2, second.Attempt);
        Assert.False(t.Observe(id, true, At(45)).Reconnect);     // espera 30 s
        Assert.True(t.Observe(id, true, At(50)).Reconnect);
    }

    [Fact]
    public void BackoffIsCappedAtOneMinute()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), RdpDropTracker.Backoff(1));
        Assert.Equal(TimeSpan.FromSeconds(45), RdpDropTracker.Backoff(3));
        Assert.Equal(TimeSpan.FromSeconds(60), RdpDropTracker.Backoff(4));
        Assert.Equal(TimeSpan.FromSeconds(60), RdpDropTracker.Backoff(40));
    }

    [Fact]
    public void ForgottenSessionsStartOver()
    {
        var t = new RdpDropTracker();
        var stopped = Guid.NewGuid();
        var running = Guid.NewGuid();
        t.Observe(stopped, true, At(0));
        t.Observe(running, true, At(0));
        t.Retain([running]);
        Assert.False(t.Observe(stopped, true, At(5)).Reconnect); // vuelve a contar el margen
        Assert.True(t.Observe(running, true, At(5)).Reconnect);
    }
}
