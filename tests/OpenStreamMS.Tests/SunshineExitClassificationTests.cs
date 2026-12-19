using OpenStreamMS.Services.Sunshine;

namespace OpenStreamMS.Tests;

/// <summary>
/// Que el cierre lo pidiera el usuario no es lo mismo que una caída: relanzar lo que acaba de
/// cerrar pelea con él, y un bucle de fallo temprano tiene que seguir contando como caída.
/// </summary>
public sealed class SunshineExitClassificationTests
{
    [Fact]
    public void QuitFromThePanelIsAUserQuit()
    {
        Assert.Equal(SunshineRunStatus.StoppedByUser,
            SunshineManager.ClassifyExit(1115, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void CleanExitAfterRunningCountsAsARestartRequest()
    {
        Assert.Equal(SunshineRunStatus.RestartRequested,
            SunshineManager.ClassifyExit(0, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void CleanExitRightAfterLaunchIsACrashLoop()
    {
        Assert.Equal(SunshineRunStatus.UnexpectedExit,
            SunshineManager.ClassifyExit(0, TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(unchecked((int)0xC0000005))]
    public void UnknownOrAbnormalExitsAreCrashes(int? exitCode)
    {
        Assert.Equal(SunshineRunStatus.UnexpectedExit,
            SunshineManager.ClassifyExit(exitCode, TimeSpan.FromMinutes(1)));
    }
}
