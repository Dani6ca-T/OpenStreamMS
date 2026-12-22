using System.Diagnostics;
using OpenStreamMS.Services.Sunshine;

namespace OpenStreamMS.Tests;

/// <summary>
/// Esperar a que el proceso de Sunshine salga tras pedirle el flush de estado: si ya no existe,
/// la salida ocurrió; si sigue vivo o Windows no deja consultarlo, no se puede dar por bueno y el
/// llamante debe mantener el kill de respaldo.
/// </summary>
public sealed class WaitForProcessExitTests
{
    [Fact]
    public void AlreadyExitedProcessCountsAsExited()
    {
        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        int pid = child.Id;
        child.WaitForExit();
        child.Dispose();

        // Hay que esperar a que el PID desaparezca de la tabla del sistema para probar el caso
        // de GetProcessById lanzando ArgumentException.
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var running = Process.GetProcessById(pid);
            }
            catch (ArgumentException)
            {
                break;
            }

            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(5),
                $"El proceso {pid} siguió existiendo tras salir.");
            Thread.Sleep(10);
        }

        Assert.True(SunshineManager.WaitForProcessExit(pid, TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void StillRunningProcessIsNotReportedAsExited()
    {
        using var current = Process.GetCurrentProcess();

        Assert.False(SunshineManager.WaitForProcessExit(current.Id, TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void RunningProcessThatExitsBeforeTimeoutCountsAsExited()
    {
        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 2 127.0.0.1 >nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

        Assert.True(SunshineManager.WaitForProcessExit(child.Id, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void TimeoutIsHonoredForARunningProcess()
    {
        using var current = Process.GetCurrentProcess();
        var timeout = TimeSpan.FromMilliseconds(300);
        var watch = Stopwatch.StartNew();

        bool exited = SunshineManager.WaitForProcessExit(current.Id, timeout);
        watch.Stop();

        Assert.False(exited);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(250),
            $"WaitForProcessExit volvió antes del timeout: {watch.ElapsedMilliseconds} ms.");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5),
            $"WaitForProcessExit tardó demasiado: {watch.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void AccessDeniedIsNotTreatedAsExited()
    {
        // El proceso Idle (PID 0) existe, pero .NET no permite abrir su handle para esperarlo
        // (Win32Exception ERROR_ACCESS_DENIED). Es el caso de estado que no se puede determinar.
        Assert.False(SunshineManager.WaitForProcessExit(0, TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void AccessDeniedOrUnreadableProcessIsNotReportedAsExited()
    {
        // Si no se puede abrir el proceso (acceso denegado u otro estado que Windows no deja
        // consultar) no hay prueba de que Sunshine haya volcado el estado: la espera devuelve
        // false y el llamante mantiene el kill de respaldo.
        Assert.False(SunshineManager.WaitForProcessExit(
            1234, TimeSpan.FromMilliseconds(50),
            _ => throw new System.ComponentModel.Win32Exception(5)));

        Assert.False(SunshineManager.WaitForProcessExit(
            1234, TimeSpan.FromMilliseconds(50),
            _ => throw new InvalidOperationException("process cannot be queried")));
    }
}