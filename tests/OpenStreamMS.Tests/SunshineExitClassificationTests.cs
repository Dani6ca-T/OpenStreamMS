using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services.Sunshine;

namespace OpenStreamMS.Tests;

/// <summary>
/// Que el cierre lo pidiera el usuario no es lo mismo que una caída: relanzar lo que acaba de
/// cerrar pelea con él, y un bucle de fallo temprano tiene que seguir contando como caída.
/// Además Windows cierra Sunshine con salida 0 al terminar la sesión (WM_ENDSESSION): solo es
/// un reinicio del host si la sesión del puesto sigue viva con su usuario dentro.
/// </summary>
public sealed class SunshineExitClassificationTests
{
    [Fact]
    public void QuitFromThePanelIsAUserQuit()
    {
        Assert.Equal(SunshineRunStatus.StoppedByUser,
            SunshineManager.ClassifyExit(1115, TimeSpan.FromSeconds(5), sessionStillSignedIn: false));
    }

    [Fact]
    public void CleanExitAfterRunningWithTheSessionStillSignedInIsARestartRequest()
    {
        Assert.Equal(SunshineRunStatus.RestartRequested,
            SunshineManager.ClassifyExit(0, TimeSpan.FromMinutes(5), sessionStillSignedIn: true));
    }

    [Fact]
    public void CleanExitAfterRunningWithTheSessionGoneOrLoggedOffIsACrash()
    {
        Assert.Equal(SunshineRunStatus.UnexpectedExit,
            SunshineManager.ClassifyExit(0, TimeSpan.FromMinutes(5), sessionStillSignedIn: false));
    }

    [Fact]
    public void CleanExitRightAfterLaunchIsACrashLoopEvenIfTheSessionIsAlive()
    {
        Assert.Equal(SunshineRunStatus.UnexpectedExit,
            SunshineManager.ClassifyExit(0, TimeSpan.FromSeconds(2), sessionStillSignedIn: true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(unchecked((int)0xC0000005))]
    public void UnknownOrAbnormalExitsAreCrashes(int? exitCode)
    {
        Assert.Equal(SunshineRunStatus.UnexpectedExit,
            SunshineManager.ClassifyExit(exitCode, TimeSpan.FromMinutes(1), sessionStillSignedIn: true));
    }

    // WTS_CONNECTSTATE_CLASS: 0 activa, 1 conectada, 4 desconectada, 5 idle, 6 listen,
    // 7 reset, 8 down, 9 init. Solo un usuario iniciado en una sesión viva cuenta.
    [Theory]
    [InlineData(0, "alice", true)]
    [InlineData(1, "alice", true)]
    [InlineData(4, "alice", true)]
    [InlineData(0, "", false)]
    [InlineData(0, null, false)]
    [InlineData(5, "alice", false)]
    [InlineData(6, "alice", false)]
    [InlineData(7, "alice", false)]
    [InlineData(8, "alice", false)]
    [InlineData(9, "alice", false)]
    public void OnlyALiveSessionWithASignedInUserCounts(int connectState, string? userName, bool expected)
    {
        Assert.Equal(expected, WindowsSessionProbe.IsUserSignedInState(connectState, userName));
    }
}
