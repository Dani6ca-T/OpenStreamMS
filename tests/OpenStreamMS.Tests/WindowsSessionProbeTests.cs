using OpenStreamMS.Core.Helpers;

namespace OpenStreamMS.Tests;

/// <summary>
/// Regla única que comparten el Core y el proveedor de Sunshine para decidir si la sesión de
/// un puesto sigue iniciada: RDP mira solo su sesión; local mira su sesión y que siga siendo la
/// consola activa. Una sonda que lanza nunca cuenta como iniciada.
/// </summary>
public sealed class WindowsSessionProbeTests
{
    [Fact]
    public void RdpSeatIgnoresTheConsoleSession()
    {
        bool consoleProbed = false;
        bool result = WindowsSessionProbe.IsSeatSessionSignedIn(
            7,
            localSeat: false,
            userSignedIn: id => id == 7,
            activeConsole: () => { consoleProbed = true; return 4; });

        Assert.True(result);
        Assert.False(consoleProbed);
    }

    [Fact]
    public void LocalSeatOnTheSameConsoleWithAUserIsSignedIn()
    {
        bool result = WindowsSessionProbe.IsSeatSessionSignedIn(
            3,
            localSeat: true,
            userSignedIn: id => id == 3,
            activeConsole: () => 3);

        Assert.True(result);
    }

    [Fact]
    public void LocalSeatAfterAConsoleSwitchIsNotSignedIn()
    {
        bool result = WindowsSessionProbe.IsSeatSessionSignedIn(
            3,
            localSeat: true,
            userSignedIn: id => id == 3,
            activeConsole: () => 4);

        Assert.False(result);
    }

    [Fact]
    public void LocalSeatWithoutAUserIsNotSignedIn()
    {
        bool result = WindowsSessionProbe.IsSeatSessionSignedIn(
            3,
            localSeat: true,
            userSignedIn: _ => false,
            activeConsole: () => 3);

        Assert.False(result);
    }

    [Fact]
    public void AThrowingUserProbeCountsAsNotSignedIn()
    {
        bool result = WindowsSessionProbe.IsSeatSessionSignedIn(
            3,
            localSeat: true,
            userSignedIn: _ => throw new InvalidOperationException("wts"),
            activeConsole: () => 3);

        Assert.False(result);
    }

    [Fact]
    public void AThrowingConsoleProbeCountsAsNotSignedIn()
    {
        bool result = WindowsSessionProbe.IsSeatSessionSignedIn(
            3,
            localSeat: true,
            userSignedIn: _ => true,
            activeConsole: () => throw new InvalidOperationException("consola"));

        Assert.False(result);
    }
}
