using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using OpenStreamMS.Services.StreamingHosts;
using OpenStreamMS.Services.StreamingHosts.Sunshine;
using OpenStreamMS.Services.Sunshine;

namespace OpenStreamMS.Tests;

/// <summary>
/// Regresiones de los defectos confirmados en la auditoría del PR #131: un sondeo que no
/// identifica al host no puede contar como listo, rotar credenciales no puede dejar viva la
/// contraseña vieja, y un proceso muerto no puede clasificarse sin mirar su código de salida.
/// Ninguna prueba necesita un sunshine.exe real, RDP ni privilegios de SYSTEM.
/// </summary>
public sealed class StreamingHostProviderFixesTests
{
    private sealed class TempDir : IDisposable
    {
        public string Path { get; }

        public TempDir()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "osms-provider-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string ConfigDir
        {
            get
            {
                var dir = System.IO.Path.Combine(Path, "config");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { /* handles del watcher en CI */ }
        }
    }

    private static StreamingHostInstanceContext Context(
        TempDir dir,
        uint windowsSession = 0,
        bool runAsSystem = false,
        string? user = "osms-test",
        string? pass = "vieja",
        int basePort = 47989,
        StreamingHostProtocols protocols = StreamingHostProtocols.Moonlight)
    {
        var options = new Dictionary<string, string?>
        {
            [SunshineHostProvider.OptionAuthUser] = user,
            [SunshineHostProvider.OptionAuthPass] = pass,
        };

        return new StreamingHostInstanceContext
        {
            SessionId = Guid.NewGuid(),
            SessionName = "Sala",
            WindowsSessionId = windowsSession,
            RunAsSystem = runAsSystem,
            RunAsUser = "Admin",
            HostExecutablePath = System.IO.Path.Combine(dir.Path, "sunshine.exe"),
            InstanceDirectory = dir.Path,
            StateDirectory = System.IO.Path.Combine(dir.Path, "state"),
            Ports = new StreamingHostPortRequest(basePort, protocols),
            Configuration = new StreamingHostConfiguration
            {
                PublishedName = "Sala",
                Protocols = protocols,
                BasePort = basePort,
                Options = options,
            },
        };
    }

    private static Task<StreamingHostResult> InitializeAsync(SunshineHostProvider provider, TempDir dir) =>
        provider.InitializeAsync(new StreamingHostInitializeContext
        {
            DataDirectory = dir.Path,
            CoreApiVersion = SunshineHostProvider.CoreApiVersion,
        });

    // ------------------------------------------------------------------ sondeo

    [Theory]
    [InlineData(null, "otro")]
    [InlineData("", "otro")]
    [InlineData("yo", null)]
    [InlineData("yo", "")]
    [InlineData("yo", "otro")]
    public void ProbeIdentityRejectsAnythingItCannotProve(string? own, string? reported) =>
        Assert.NotNull(SunshineHostProvider.ProbeIdentityProblem(own, reported));

    [Fact]
    public void ProbeIdentityAcceptsTheSameUniqueIdIgnoringCase() =>
        Assert.Null(SunshineHostProvider.ProbeIdentityProblem("A1B2", "a1b2"));

    [Fact]
    public async Task ProbeWithoutOwnUniqueIdDoesNotReportTheHostAsReachable()
    {
        using var dir = new TempDir();
        var ctx = Context(dir);
        var provider = new SunshineHostProvider();
        var instance = provider.RegisterInstanceForTests(ctx);

        // Proceso "vivo" (el propio de la prueba) para pasar el primer filtro, pero sin state file:
        // sin uniqueid propio no se puede confirmar que el puerto sea de esta instancia.
        using var self = Process.GetCurrentProcess();
        instance.Process = new ProcessIdentity(
            self.Id, new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero));

        var probe = await provider.ProbeReadinessAsync(ctx.SessionId);

        Assert.True(probe.IsSuccess);
        Assert.False(probe.Value!.Reachable);
        Assert.Contains("uniqueid", probe.Value.Detail);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task WebRtcOnlyIsNotReachableJustBecauseThePanelPortAccepts()
    {
        using var dir = new TempDir();
        File.WriteAllText(System.IO.Path.Combine(dir.Path, "sunshine.exe"), "no es un ejecutable");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int panelPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var ctx = Context(dir, basePort: panelPort - 1, protocols: StreamingHostProtocols.WebRtc);
            var provider = new SunshineHostProvider();
            var instance = provider.RegisterInstanceForTests(ctx);

            using var self = Process.GetCurrentProcess();
            instance.Process = new ProcessIdentity(
                self.Id, new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero));

            // El probe acota el connect de loopback a 3 s. En una máquina muy cargada ese connect
            // puede agotarse por entorno, no por comportamiento: se reintenta una vez para no dejar
            // el CI rojo de forma intermitente. Un fallo real vuelve a fallar en el segundo intento.
            var probe = await provider.ProbeReadinessAsync(ctx.SessionId);
            if (!probe.Value!.Reachable &&
                !probe.Value.Detail!.Contains("uniqueid", StringComparison.Ordinal))
            {
                probe = await provider.ProbeReadinessAsync(ctx.SessionId);
            }

            Assert.True(probe.IsSuccess);
            Assert.False(probe.Value!.Reachable);
            Assert.Contains("uniqueid", probe.Value.Detail);
            await provider.DisposeAsync();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ProbeRejectsAForeignListenerThatAnswersOnThePort()
    {
        using var dir = new TempDir();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var ctx = Context(dir, basePort: port);
        // El host dice ser MIO; al otro lado contesta otro uniqueid: no es esta instancia.
        File.WriteAllText(System.IO.Path.Combine(dir.ConfigDir, "sunshine_state.json"),
            """{"root":{"uniqueid":"MIO"}}""");

        // Si la sonda no llega a conectar (proxy, firewall o un fallo del propio probe), el accept
        // no debe quedarse esperando para siempre: el test falla por timeout, no cuelga la suite.
        using var acceptCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(acceptCts.Token);
            await using var stream = client.GetStream();

            // Hay que consumir la peticion antes de contestar: cerrar con datos sin leer manda RST
            // y el cliente puede perder la respuesta (test intermitente).
            var buffer = new byte[1024];
            var request = new StringBuilder();
            while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                int read = await stream.ReadAsync(buffer, acceptCts.Token);
                if (read == 0) break;
                request.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            const string body =
                "<root><uniqueid>AJENO</uniqueid><hostname>otro</hostname><state>IDLE</state></root>";
            var response = "HTTP/1.1 200 OK\r\nContent-Type: text/xml\r\nContent-Length: " +
                           Encoding.UTF8.GetByteCount(body) + "\r\nConnection: close\r\n\r\n" + body;
            await stream.WriteAsync(Encoding.UTF8.GetBytes(response));
            await stream.FlushAsync();
        });

        var provider = new SunshineHostProvider();
        var instance = provider.RegisterInstanceForTests(ctx);
        using var self = Process.GetCurrentProcess();
        instance.Process = new ProcessIdentity(
            self.Id, new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero));

        try
        {
            var probe = await provider.ProbeReadinessAsync(ctx.SessionId);
            await server.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(probe.IsSuccess);
            Assert.False(probe.Value!.Reachable);
            Assert.Contains("AJENO", probe.Value.Detail);
        }
        finally
        {
            acceptCts.Cancel();
            listener.Stop();
            try { await server.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* cancelado al cerrar el listener */ }
            await provider.DisposeAsync();
        }
    }

    // ------------------------------------------------------------- contexto vivo

    [Fact]
    public void AnyChangeOfTheLaunchContextMarksTheInstanceAsStale()
    {
        using var dir = new TempDir();
        var current = Context(dir);

        Assert.False(SunshineHostProvider.IsStaleContext(current, current));
        // Windows no distingue mayúsculas en rutas: el mismo contexto con otra caja no es cambio.
        Assert.False(SunshineHostProvider.IsStaleContext(
            current, current with { HostExecutablePath = current.HostExecutablePath.ToUpperInvariant() }));

        Assert.True(SunshineHostProvider.IsStaleContext(
            current, current with { HostExecutablePath = current.HostExecutablePath + ".bak" }));
        Assert.True(SunshineHostProvider.IsStaleContext(
            current, current with { WindowsSessionId = 7 }));
        Assert.True(SunshineHostProvider.IsStaleContext(
            current, current with { RunAsSystem = true }));
        Assert.True(SunshineHostProvider.IsStaleContext(
            current, current with { InstanceDirectory = current.InstanceDirectory + "-otra" }));
        Assert.True(SunshineHostProvider.IsStaleContext(
            current, current with { StateDirectory = current.StateDirectory + "-otro" }));
        Assert.True(SunshineHostProvider.IsStaleContext(
            current, current with { Configuration = current.Configuration with { BasePort = 48000 } }));
    }

    // ------------------------------------------------------------ código de salida

    [Theory]
    [InlineData(1115, 5, false, StreamingHostExitKind.UserQuit)]
    [InlineData(0, 300, true, StreamingHostExitKind.UserRestart)]
    [InlineData(0, 300, false, StreamingHostExitKind.Crash)]
    [InlineData(0, 2, true, StreamingHostExitKind.Crash)]
    [InlineData(null, 60, true, StreamingHostExitKind.Crash)]
    [InlineData(-1, 60, true, StreamingHostExitKind.Crash)]
    public void DeadProcessIsClassifiedByItsRealExitCode(
        int? exitCode, int uptimeSeconds, bool sessionStillSignedIn, StreamingHostExitKind expected) =>
        Assert.Equal(expected,
            SunshineHostProvider.ClassifyExitKind(exitCode, TimeSpan.FromSeconds(uptimeSeconds), sessionStillSignedIn));

    [Fact]
    public async Task StatusOfADeadProcessIsCrashedInsteadOfRunning()
    {
        using var dir = new TempDir();
        var ctx = Context(dir);
        var provider = new SunshineHostProvider();
        var instance = provider.RegisterInstanceForTests(ctx);

        using var dead = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        int pid = dead.Id;
        var startedAt = new DateTimeOffset(dead.StartTime.ToUniversalTime(), TimeSpan.Zero);
        dead.WaitForExit();

        // PID muerto y sin handle propio (el manager nunca lo lanzó): la única lectura honesta es caída.
        instance.Process = new ProcessIdentity(pid, startedAt);
        var status = await provider.GetStatusAsync(ctx.SessionId);

        Assert.True(status.IsSuccess);
        Assert.Equal(StreamingHostRuntimeState.Crashed, status.Value!.State);
        Assert.Equal(StreamingHostExitKind.Crash, status.Value.ExitKind);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task StatusOfAUserQuitIsNotReportedAsCrash()
    {
        using var dir = new TempDir();
        var ctx = Context(dir);
        var provider = new SunshineHostProvider();
        var instance = provider.RegisterInstanceForTests(ctx);

        using var dead = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 1115")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        int pid = dead.Id;
        var startedAt = new DateTimeOffset(dead.StartTime.ToUniversalTime(), TimeSpan.Zero);
        dead.WaitForExit();

        instance.Process = new ProcessIdentity(pid, startedAt);
        instance.Manager.SetLastExitCodeForTests(1115);

        var status = await provider.GetStatusAsync(ctx.SessionId);

        Assert.Equal(StreamingHostRuntimeState.Stopped, status.Value!.State);
        Assert.Equal(StreamingHostExitKind.UserQuit, status.Value.ExitKind);
        Assert.Contains("1115", status.Value.Detail);
        await provider.DisposeAsync();
    }

    [Theory]
    [InlineData(true, StreamingHostRuntimeState.Stopped, StreamingHostExitKind.UserRestart)]
    [InlineData(false, StreamingHostRuntimeState.Crashed, StreamingHostExitKind.Crash)]
    public async Task CleanExitIsARestartOnlyWhileTheSeatSessionStillHasAUser(
        bool sessionSignedIn, StreamingHostRuntimeState expectedState, StreamingHostExitKind expectedExit)
    {
        using var dir = new TempDir();
        var ctx = Context(dir, windowsSession: 7);
        uint? probedSession = null;
        int probes = 0;
        var provider = new SunshineHostProvider(sessionId =>
        {
            probedSession = sessionId;
            probes++;
            return sessionSignedIn;
        });
        var instance = provider.RegisterInstanceForTests(ctx);

        using var dead = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        int pid = dead.Id;
        var startedAt = new DateTimeOffset(dead.StartTime.ToUniversalTime(), TimeSpan.Zero);
        dead.WaitForExit();

        // Murió hace más de la ventana de arranque: con la sesión viva el 0 sería reinicio.
        instance.Process = new ProcessIdentity(pid, startedAt - TimeSpan.FromMinutes(5));
        instance.Manager.SetLastExitCodeForTests(0);

        var status = await provider.GetStatusAsync(ctx.SessionId);

        Assert.True(status.IsSuccess);
        Assert.Equal(expectedState, status.Value!.State);
        Assert.Equal(expectedExit, status.Value.ExitKind);
        Assert.Equal(7u, probedSession);
        // GetStatusAsync consulta WTS una sola vez y no bloquea esperando un cierre de sesión.
        Assert.Equal(1, probes);
        if (sessionSignedIn) Assert.Contains("exit 0", status.Value.Detail);
        await provider.DisposeAsync();
    }

    private static (Process Dead, ProcessIdentity Identity) DeadCleanExitStartedLongAgo()
    {
        var dead = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        int pid = dead.Id;
        var startedAt = new DateTimeOffset(dead.StartTime.ToUniversalTime(), TimeSpan.Zero);
        dead.WaitForExit();
        // Murió hace más de la ventana de arranque: con la sesión viva el 0 sería reinicio.
        return (dead, new ProcessIdentity(pid, startedAt - TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task LocalSeatAfterAFastUserSwitchIsACrashEvenIfTheStartSessionStillHasAUser()
    {
        // El puesto local arrancó en la sesión de consola 3; después otro usuario pasó a ser la
        // consola activa (4). Aunque WTS siga viendo usuario en la 3, el puesto ya no está ahí:
        // la salida 0 es la caída/sesión terminada, no un reinicio pedido.
        using var dir = new TempDir();
        var ctx = Context(dir, windowsSession: 0);
        uint activeConsoleSession = 3;
        uint? probed = null;
        var provider = new SunshineHostProvider(
            id => { probed = id; return id == 3; },
            () => activeConsoleSession);
        var instance = provider.RegisterInstanceForTests(ctx);
        activeConsoleSession = 4;

        var (dead, identity) = DeadCleanExitStartedLongAgo();
        using (dead)
        {
            instance.Process = identity;
            instance.Manager.SetLastExitCodeForTests(0);

            var status = await provider.GetStatusAsync(ctx.SessionId);

            Assert.True(status.IsSuccess);
            Assert.Equal(3u, probed);
            Assert.Equal(StreamingHostRuntimeState.Crashed, status.Value!.State);
            Assert.Equal(StreamingHostExitKind.Crash, status.Value.ExitKind);
        }
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task LocalSeatStillOnItsStartConsoleSessionWithAUserIsARestartRequest()
    {
        using var dir = new TempDir();
        var ctx = Context(dir, windowsSession: 0);
        uint? probed = null;
        var provider = new SunshineHostProvider(
            id => { probed = id; return true; },
            () => 3);
        var instance = provider.RegisterInstanceForTests(ctx);

        var (dead, identity) = DeadCleanExitStartedLongAgo();
        using (dead)
        {
            instance.Process = identity;
            instance.Manager.SetLastExitCodeForTests(0);

            var status = await provider.GetStatusAsync(ctx.SessionId);

            Assert.True(status.IsSuccess);
            Assert.Equal(3u, probed);
            Assert.Equal(StreamingHostRuntimeState.Stopped, status.Value!.State);
            Assert.Equal(StreamingHostExitKind.UserRestart, status.Value.ExitKind);
        }
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task LocalSeatWhoseStartSessionLoggedOffIsACrash()
    {
        using var dir = new TempDir();
        var ctx = Context(dir, windowsSession: 0);
        uint? probed = null;
        var provider = new SunshineHostProvider(
            id => { probed = id; return false; },
            () => 3);
        var instance = provider.RegisterInstanceForTests(ctx);

        var (dead, identity) = DeadCleanExitStartedLongAgo();
        using (dead)
        {
            instance.Process = identity;
            instance.Manager.SetLastExitCodeForTests(0);

            var status = await provider.GetStatusAsync(ctx.SessionId);

            Assert.True(status.IsSuccess);
            Assert.Equal(3u, probed);
            Assert.Equal(StreamingHostRuntimeState.Crashed, status.Value!.State);
            Assert.Equal(StreamingHostExitKind.Crash, status.Value.ExitKind);
        }
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task RdpSeatIsNotAffectedByTheConsoleSessionCheck()
    {
        // Puesto RDP en la sesión 7: aunque la consola activa sea otra, no se le aplica la
        // comprobación de consola; con usuario en la 7 la salida 0 sigue siendo reinicio.
        using var dir = new TempDir();
        var ctx = Context(dir, windowsSession: 7);
        uint? probed = null;
        int activeConsoleCalls = 0;
        var provider = new SunshineHostProvider(
            id => { probed = id; return true; },
            () => { activeConsoleCalls++; return 4; });
        var instance = provider.RegisterInstanceForTests(ctx);

        var (dead, identity) = DeadCleanExitStartedLongAgo();
        using (dead)
        {
            instance.Process = identity;
            instance.Manager.SetLastExitCodeForTests(0);

            var status = await provider.GetStatusAsync(ctx.SessionId);

            Assert.True(status.IsSuccess);
            Assert.Equal(7u, probed);
            Assert.Equal(0, activeConsoleCalls);
            Assert.Equal(StreamingHostRuntimeState.Stopped, status.Value!.State);
            Assert.Equal(StreamingHostExitKind.UserRestart, status.Value.ExitKind);
        }
        await provider.DisposeAsync();
    }

    // ---------------------------------------------------------------- credenciales

    [Fact]
    public async Task RotatingCredentialsAlsoUpdatesWhatTheProviderAndTheManagerUse()
    {
        using var dir = new TempDir();
        var ctx = Context(dir);
        var provider = new SunshineHostProvider();
        provider.RegisterInstanceForTests(ctx);

        var before = await provider.EnsureCredentialsAsync(ctx.SessionId, rotate: false);
        Assert.Equal("osms-test", before.Value!.Username);

        var rotated = await provider.EnsureCredentialsAsync(ctx.SessionId, rotate: true);
        Assert.True(rotated.IsSuccess);
        Assert.NotEqual("vieja", rotated.Value!.PlainPassword);

        // El fallo original: esta segunda lectura devolvía la contraseña vieja.
        var after = await provider.EnsureCredentialsAsync(ctx.SessionId, rotate: false);
        Assert.Equal(rotated.Value, after.Value);

        // Y el state file que Sunshine leerá al arrancar también quedó con la nueva.
        var state = JsonNode.Parse(File.ReadAllText(
            System.IO.Path.Combine(dir.ConfigDir, "sunshine_state.json")))!.AsObject();
        Assert.Equal(rotated.Value.Username, state["username"]!.GetValue<string>());

        // El backup es lo que restaura el siguiente arranque: si no se sincroniza, la rotación
        // se deshace sola al reiniciar el servicio.
        var backup = JsonNode.Parse(File.ReadAllText(
            System.IO.Path.Combine(dir.Path, "state", "sunshine_state.json")))!.AsObject();
        Assert.Equal(rotated.Value.Username, backup["username"]!.GetValue<string>());

        await provider.DisposeAsync();
    }

    // ------------------------------------------------------------------ diagnóstico

    [Fact]
    public async Task DiagnosticsFindsTheLogSunshineActuallyWrites()
    {
        using var dir = new TempDir();
        var ctx = Context(dir);
        var expected = System.IO.Path.Combine(dir.ConfigDir, "sunshine.log");
        File.WriteAllText(expected, "log de sunshine");

        var provider = new SunshineHostProvider();
        provider.RegisterInstanceForTests(ctx);

        var diagnostics = await provider.GetDiagnosticsAsync(ctx.SessionId);

        Assert.True(diagnostics.IsSuccess);
        Assert.Equal(expected, diagnostics.Value!.LogPath);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task DiagnosticsDoesNotInventALogPath()
    {
        using var dir = new TempDir();
        var ctx = Context(dir);
        var provider = new SunshineHostProvider();
        provider.RegisterInstanceForTests(ctx);

        var diagnostics = await provider.GetDiagnosticsAsync(ctx.SessionId);

        Assert.Null(diagnostics.Value!.LogPath);
        await provider.DisposeAsync();
    }

    // ------------------------------------------------------------------ apagado

    [Fact]
    public void StopOptionsKeepTheContractDefaultsAndItsBounds()
    {
        var byDefault = SunshineHostProvider.NormalizeStopOptions(null);
        Assert.True(byDefault.Graceful);
        Assert.Equal(TimeSpan.FromSeconds(10), byDefault.Timeout);

        var fast = SunshineHostProvider.NormalizeStopOptions(
            new StreamingHostStopOptions { Graceful = false, Timeout = TimeSpan.FromSeconds(2) });
        Assert.False(fast.Graceful);
        Assert.Equal(TimeSpan.FromSeconds(2), fast.Timeout);

        var noWait = SunshineHostProvider.NormalizeStopOptions(
            new StreamingHostStopOptions { Timeout = TimeSpan.Zero });
        Assert.False(noWait.Graceful);
        Assert.Equal(TimeSpan.Zero, noWait.Timeout);

        var endless = SunshineHostProvider.NormalizeStopOptions(
            new StreamingHostStopOptions { Timeout = TimeSpan.FromHours(1) });
        Assert.True(endless.Timeout <= TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task NonGracefulStopOfAStoppedHostIsImmediateAndLeavesItStopped()
    {
        using var dir = new TempDir();
        var ctx = Context(dir);
        var provider = new SunshineHostProvider();
        provider.RegisterInstanceForTests(ctx);

        var watch = Stopwatch.StartNew();
        var stop = await provider.StopAsync(
            ctx.SessionId, new StreamingHostStopOptions { Graceful = false, Timeout = TimeSpan.Zero });
        watch.Stop();

        Assert.True(stop.IsSuccess);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));

        var status = await provider.GetStatusAsync(ctx.SessionId);
        Assert.Equal(StreamingHostRuntimeState.Stopped, status.Value!.State);
        Assert.Equal(StreamingHostExitKind.None, status.Value.ExitKind);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task StartingWithAnAlreadyCancelledTokenReturnsCancelledInsteadOfThrowing()
    {
        using var dir = new TempDir();
        var ctx = Context(dir);
        var provider = new SunshineHostProvider();
        await InitializeAsync(provider, dir);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await provider.StartAsync(ctx, cts.Token);

        Assert.False(result.IsSuccess);
        Assert.Equal(StreamingHostErrorCode.Cancelled, result.Error!.Code);
        Assert.Equal(0, provider.CreatedInstanceCount);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task ChangedWindowsSessionRebuildsTheInstanceInsteadOfReusingIt()
    {
        using var dir = new TempDir();
        var first = Context(dir, windowsSession: 3);
        File.WriteAllText(first.HostExecutablePath, "no es un ejecutable");

        var provider = new SunshineHostProvider();
        await InitializeAsync(provider, dir);

        await provider.StartAsync(first);
        Assert.Equal(1, provider.CreatedInstanceCount);

        // Misma configuración, otra sesión de Windows: reutilizar el manager lanzaría el host
        // en la sesión equivocada con las carpetas de la anterior.
        await provider.StartAsync(first with { WindowsSessionId = 4 });

        Assert.Equal(2, provider.CreatedInstanceCount);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task LocalSeatRefreshesTheSeatSessionIdOnTheNextStartAfterStop()
    {
        using var dir = new TempDir();
        var ctx = Context(dir, windowsSession: 0);
        File.WriteAllText(ctx.HostExecutablePath, "no es un ejecutable");
        uint activeConsole = 3;
        var provider = new SunshineHostProvider(id => id == activeConsole, () => activeConsole);
        await InitializeAsync(provider, dir);

        // Arranque con la consola activa 3: CreateInstance fija SeatSessionId a 3.
        var first = await provider.StartAsync(ctx);
        Assert.False(first.IsSuccess);
        Assert.Equal(3u, provider.SeatSessionIdForTests(ctx.SessionId));

        // Stop no desregistra la instancia; el siguiente Start la reutiliza.
        var stop = await provider.StopAsync(
            ctx.SessionId, new StreamingHostStopOptions { Graceful = false, Timeout = TimeSpan.Zero });
        Assert.True(stop.IsSuccess);
        Assert.Equal(1, provider.RegisteredInstanceCount);

        activeConsole = 4;
        var second = await provider.StartAsync(ctx);

        // El nuevo lanzamiento debe usar la sesión 4, no la 3 que quedó fijada al crear la instancia.
        Assert.False(second.IsSuccess);
        Assert.Equal(4u, provider.SeatSessionIdForTests(ctx.SessionId));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task StartDoesNotRefreshSeatSessionIdWhileAProcessIsTracked()
    {
        using var dir = new TempDir();
        var ctx = Context(dir, windowsSession: 0);
        File.WriteAllText(ctx.HostExecutablePath, "no es un ejecutable");
        uint activeConsole = 3;
        var provider = new SunshineHostProvider(id => id == 3, () => activeConsole);
        await InitializeAsync(provider, dir);
        var instance = provider.RegisterInstanceForTests(ctx);
        Assert.Equal(3u, instance.SeatSessionId);

        var (dead, identity) = DeadCleanExitStartedLongAgo();
        using (dead)
        {
            instance.Process = identity;
            activeConsole = 4;
            await provider.StartAsync(ctx);

            // Con un proceso seguido la sesión de arranque no cambia: clasificar su salida
            // necesita la sesión en la que arrancó (3), no la consola actual (4).
            Assert.Equal(3u, instance.SeatSessionId);
        }
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task StartRefreshesSeatSessionIdAfterGetStatusClassifiesADeadProcessAsCrash()
    {
        using var dir = new TempDir();
        var ctx = Context(dir, windowsSession: 0);
        File.WriteAllText(ctx.HostExecutablePath, "no es un ejecutable");
        uint activeConsole = 3;
        var provider = new SunshineHostProvider(id => id == activeConsole, () => activeConsole);
        await InitializeAsync(provider, dir);
        var instance = provider.RegisterInstanceForTests(ctx);
        Assert.Equal(3u, instance.SeatSessionId);

        var (dead, identity) = DeadCleanExitStartedLongAgo();
        using (dead)
        {
            instance.Process = identity;
            instance.Manager.SetLastExitCodeForTests(0);
            activeConsole = 4;

            var status = await provider.GetStatusAsync(ctx.SessionId);

            Assert.True(status.IsSuccess);
            Assert.Equal(StreamingHostRuntimeState.Crashed, status.Value!.State);
            Assert.Equal(StreamingHostExitKind.Crash, status.Value.ExitKind);

            // Tras clasificar la muerte, el siguiente arranque debe usar la consola actual (4),
            // no la sesión de arranque antigua (3).
            await provider.StartAsync(ctx);

            Assert.Equal(4u, instance.SeatSessionId);
        }
        await provider.DisposeAsync();
    }

    // ------------------------------------------------------------------ carrera

    [Fact]
    public async Task ConcurrentStartsForOneSessionBuildASingleManager()
    {
        using var dir = new TempDir();
        var ctx = Context(dir);
        // El binario no es ejecutable: el lanzamiento falla rápido, pero ya pasó por CreateInstance.
        File.WriteAllText(ctx.HostExecutablePath, "no es un ejecutable");

        var provider = new SunshineHostProvider();
        await InitializeAsync(provider, dir);

        var results = await Task.WhenAll(provider.StartAsync(ctx), provider.StartAsync(ctx));

        Assert.All(results, result => Assert.False(result.IsSuccess));
        Assert.Equal(1, provider.CreatedInstanceCount);
        Assert.Equal(1, provider.RegisteredInstanceCount);
        await provider.DisposeAsync();
    }

    // ------------------------------------------------------------------ terminal

    [Fact]
    public async Task DisposeLeavesTheProviderTerminal()
    {
        using var dir = new TempDir();
        var ctx = Context(dir);
        var provider = new SunshineHostProvider();
        await InitializeAsync(provider, dir);
        provider.RegisterInstanceForTests(ctx);
        Assert.Equal(1, provider.RegisteredInstanceCount);

        await provider.DisposeAsync();

        Assert.Equal(0, provider.RegisteredInstanceCount);
        Assert.Equal(StreamingHostErrorCode.Internal, (await provider.StartAsync(ctx)).Error!.Code);
        Assert.Equal(StreamingHostErrorCode.Internal,
            (await provider.GetStatusAsync(ctx.SessionId)).Error!.Code);
        Assert.Equal(StreamingHostErrorCode.Internal,
            (await provider.ProbeReadinessAsync(ctx.SessionId)).Error!.Code);
        Assert.Equal(StreamingHostErrorCode.Internal,
            (await provider.EnsureCredentialsAsync(ctx.SessionId, rotate: true)).Error!.Code);

        await provider.DisposeAsync();   // idempotente: un segundo apagado no lanza
    }

    // ------------------------------------------------------------ uniqueid (sin tocar)

    [Fact]
    public void UniqueIdGuardStillRewritesADuplicateAndKeepsPairings()
    {
        using var dir = new TempDir();
        var exe = System.IO.Path.Combine(dir.Path, "sunshine.exe");
        File.WriteAllText(exe, "");
        var stateFile = System.IO.Path.Combine(dir.ConfigDir, "sunshine_state.json");
        File.WriteAllText(stateFile,
            """{"username":"u","root":{"uniqueid":"DUPLICADO","named_devices":["55:66:77:88:99:AA"]}}""");

        var manager = new SunshineManager(
            exe, false, new SunshineConfigurator.SunshineConfig(47989),
            credentials: null,
            uniqueIdTaken: id => string.Equals(id, "DUPLICADO", StringComparison.OrdinalIgnoreCase));

        manager.EnsureOwnUniqueId();

        var root = JsonNode.Parse(File.ReadAllText(stateFile))!.AsObject()["root"]!.AsObject();
        Assert.NotEqual("DUPLICADO", root["uniqueid"]!.GetValue<string>());
        Assert.NotNull(root["named_devices"]);
    }

    [Fact]
    public void UniqueIdGuardCreatesAnIdWhenTheStateHasNone()
    {
        using var dir = new TempDir();
        var exe = System.IO.Path.Combine(dir.Path, "sunshine.exe");
        File.WriteAllText(exe, "");
        var stateFile = System.IO.Path.Combine(dir.ConfigDir, "sunshine_state.json");
        File.WriteAllText(stateFile, """{"username":"u"}""");
        var backupFile = System.IO.Path.Combine(dir.Path, "state", "sunshine_state.json");

        var manager = new SunshineManager(
            exe, false, new SunshineConfigurator.SunshineConfig(47989),
            credentials: null,
            statePersistPath: backupFile,
            uniqueIdTaken: _ => false);

        manager.EnsureOwnUniqueId();

        var root = JsonNode.Parse(File.ReadAllText(stateFile))!.AsObject()["root"]!.AsObject();
        Assert.False(string.IsNullOrWhiteSpace(root["uniqueid"]!.GetValue<string>()));

        // El backup tiene que llevar el mismo id o el próximo arranque restauraría otro.
        var backupRoot = JsonNode.Parse(File.ReadAllText(backupFile))!.AsObject()["root"]!.AsObject();
        Assert.Equal(root["uniqueid"]!.GetValue<string>(), backupRoot["uniqueid"]!.GetValue<string>());
    }

    [Fact]
    public void UniqueIdGuardWritesTheGeneratedIdIntoAProtectedBackup()
    {
        using var dir = new TempDir();
        var exe = System.IO.Path.Combine(dir.Path, "sunshine.exe");
        File.WriteAllText(exe, "");
        var stateFile = System.IO.Path.Combine(dir.ConfigDir, "sunshine_state.json");
        // Activo sin named_devices: el mirror normal se niega a pisar un backup que sí los tiene.
        File.WriteAllText(stateFile, """{"username":"u"}""");
        var backupFile = System.IO.Path.Combine(dir.Path, "state", "sunshine_state.json");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(backupFile)!);
        File.WriteAllText(backupFile, """{"root":{"uniqueid":"VIEJO","named_devices":["tv"]}}""");

        var manager = new SunshineManager(
            exe, false, new SunshineConfigurator.SunshineConfig(47989),
            credentials: null,
            statePersistPath: backupFile,
            uniqueIdTaken: _ => false);

        manager.EnsureOwnUniqueId();

        var activeId = JsonNode.Parse(File.ReadAllText(stateFile))!.AsObject()["root"]!.AsObject()["uniqueid"]!.GetValue<string>();
        var backupRoot = JsonNode.Parse(File.ReadAllText(backupFile))!.AsObject()["root"]!.AsObject();
        Assert.Equal(activeId, backupRoot["uniqueid"]!.GetValue<string>());
        // El pareo del backup no se toca al sincronizar el id.
        Assert.Contains("tv", backupRoot["named_devices"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void UniqueIdGuardLeavesAnIdNobodyElseUses()
    {
        using var dir = new TempDir();
        var exe = System.IO.Path.Combine(dir.Path, "sunshine.exe");
        File.WriteAllText(exe, "");
        var stateFile = System.IO.Path.Combine(dir.ConfigDir, "sunshine_state.json");
        File.WriteAllText(stateFile, """{"root":{"uniqueid":"PROPIO"}}""");

        var manager = new SunshineManager(
            exe, false, new SunshineConfigurator.SunshineConfig(47989),
            credentials: null,
            uniqueIdTaken: _ => false);

        manager.EnsureOwnUniqueId();

        var root = JsonNode.Parse(File.ReadAllText(stateFile))!.AsObject()["root"]!.AsObject();
        Assert.Equal("PROPIO", root["uniqueid"]!.GetValue<string>());
    }
}