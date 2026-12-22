using System.Diagnostics;
using System.Reflection;
using OpenStreamMS.Services.Sunshine;

namespace OpenStreamMS.Tests;

/// <summary>
/// Salida 0 de Sunshine con la sesión aún iniciada: la primera consulta WTS no basta para
/// relanzar en el mismo tick. El siguiente EnsureRunning vuelve a consultar sin dormir hilo:
/// si la sesión ya no tiene usuario se trata como caída; si sigue iniciada se relanza.
/// </summary>
public sealed class SunshineDeferredRecheckTests
{
    private sealed class DeadCleanExit : IDisposable
    {
        public DeadCleanExit()
        {
            Child = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            Pid = Child.Id;
            Child.WaitForExit();
        }

        public Process Child { get; }
        public int Pid { get; }

        public void Dispose()
        {
            try { Child.Dispose(); } catch { }
        }
    }

    private static string MissingExePath =>
        Path.Combine(Path.GetTempPath(), "osms-recheck-missing", "sunshine.exe");

    private static SunshineManager ManagerWithDeadCleanExit(
        Func<uint, bool> probe, DeadCleanExit dead, string? exePath = null)
    {
        var manager = new SunshineManager(
            exePath ?? MissingExePath,
            false,
            new SunshineConfigurator.SunshineConfig(StreamPort: 47989),
            envOverrides: new Dictionary<string, string> { ["OSMS_TEST"] = "1" },
            sessionSignedIn: probe);

        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(SunshineManager).GetField("_sunshinePid", flags)!.SetValue(manager, dead.Pid);
        typeof(SunshineManager).GetField("_trackedProcess", flags)!.SetValue(manager, dead.Child);
        typeof(SunshineManager).GetField("_lastStartLocal", flags)!.SetValue(manager, DateTime.Now.AddMinutes(-5));
        typeof(SunshineManager).GetField("_configured", flags)!.SetValue(manager, true);
        return manager;
    }

    [Fact]
    public void FirstSignedInProbeDoesNotRelaunchInTheSameTick()
    {
        using var dead = new DeadCleanExit();
        int probes = 0;
        var manager = ManagerWithDeadCleanExit(_ => { probes++; return true; }, dead);

        var result = manager.EnsureRunning(7);

        // El primer tick solo registra la observación y devuelve RestartRequested; no entra
        // en la ruta de lanzamiento (que con el exe ausente devolvería LaunchFailed).
        Assert.Equal(SunshineRunStatus.RestartRequested, result.Status);
        Assert.Equal(0, result.Pid);
        Assert.Equal(1, probes);
    }

    [Fact]
    public void SecondProbeGoneClassifiesAsCrash()
    {
        using var dead = new DeadCleanExit();
        int probes = 0;
        var manager = ManagerWithDeadCleanExit(_ => ++probes == 1, dead);

        var first = manager.EnsureRunning(7);
        var second = manager.EnsureRunning(7);

        Assert.Equal(SunshineRunStatus.RestartRequested, first.Status);
        Assert.Equal(SunshineRunStatus.UnexpectedExit, second.Status);
        Assert.Equal(0, second.ExitCode);
        Assert.Equal(2, probes);
    }

    [Fact]
    public void SecondProbeStillSignedInRelaunches()
    {
        var dir = Path.Combine(Path.GetTempPath(), "osms-recheck-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var exe = Path.Combine(dir, "sunshine.exe");
            File.WriteAllText(exe, "");
            using var dead = new DeadCleanExit();
            int probes = 0;
            var manager = ManagerWithDeadCleanExit(_ => { probes++; return true; }, dead, exe);

            var first = manager.EnsureRunning(7);
            var second = manager.EnsureRunning(7);

            Assert.Equal(SunshineRunStatus.RestartRequested, first.Status);
            // El exe de prueba es un archivo vacío: se asume que no puede arrancar, por eso
            // la expectativa es LaunchFailed al intentar relanzar.
            Assert.Equal(SunshineRunStatus.LaunchFailed, second.Status);
            Assert.Equal(2, probes);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FirstProbeNotSignedInGoesToCrashPathImmediately()
    {
        using var dead = new DeadCleanExit();
        int probes = 0;
        var manager = ManagerWithDeadCleanExit(_ => { probes++; return false; }, dead);

        var result = manager.EnsureRunning(7);

        Assert.Equal(SunshineRunStatus.UnexpectedExit, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, probes);
    }

    /// <summary>
    /// Sin inyectar nada: el proceso se sigue por PID, como en un arranque real, y muere después.
    /// </summary>
    [Theory]
    [InlineData(0, SunshineRunStatus.RestartRequested)]
    [InlineData(1115, SunshineRunStatus.StoppedByUser)]
    [InlineData(1, SunshineRunStatus.UnexpectedExit)]
    public void ReadsTheExitCodeOfAProcessTrackedByPid(int exitCode, SunshineRunStatus expected)
    {
        var manager = new SunshineManager(
            MissingExePath,
            false,
            new SunshineConfigurator.SunshineConfig(StreamPort: 47989),
            envOverrides: new Dictionary<string, string> { ["OSMS_TEST"] = "1" },
            sessionSignedIn: _ => true);

        // Espera una línea en stdin: así sigue vivo hasta después de TrackProcess.
        var child = Process.Start(new ProcessStartInfo("cmd.exe", $"/c set /p x= & exit {exitCode}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        })!;
        int pid = child.Id;
        manager.TrackProcess(pid);
        child.StandardInput.WriteLine();
        Assert.True(child.WaitForExit(10_000));
        // Sin este handle solo queda el que haya abierto el manager.
        child.Dispose();

        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(SunshineManager).GetField("_sunshinePid", flags)!.SetValue(manager, pid);
        typeof(SunshineManager).GetField("_lastStartLocal", flags)!.SetValue(manager, DateTime.Now.AddMinutes(-5));

        var result = manager.EnsureRunning(7);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(expected, result.Status);
    }
}
