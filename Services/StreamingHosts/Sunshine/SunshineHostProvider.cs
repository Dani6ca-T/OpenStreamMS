using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using OpenStreamMS.Core.Api;
using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services.Sunshine;

namespace OpenStreamMS.Services.StreamingHosts.Sunshine;

/// <summary>
/// Primer proveedor del contrato (paso 2 de la discusión #71): Sunshine envuelto sin cambiar
/// lo que ya hacía SunshineManager y SunshineConfigurator. No decide puertos entre sesiones,
/// ni sesiones de Windows, ni firewall: eso sigue siendo del Core.
/// <para>
/// Lo que sí aporta sobre el código anterior: identificación del proceso por PID + hora de
/// arranque (Windows recicla PIDs), un sondeo de disponibilidad que pregunta al host como
/// preguntaría un cliente, y una clasificación de por qué se cayó.
/// </para>
/// </summary>
public sealed class SunshineHostProvider : IStreamingHostProvider
{
    public const string ProviderId = "sunshine";
    public const string CoreApiVersion = "1.0";

    // Claves de StreamingHostConfiguration.Options que entiende este proveedor.
    public const string OptionCapture = "capture";
    public const string OptionEncoder = "encoder";
    public const string OptionOutputName = "outputName";
    public const string OptionOriginWebUiAllowed = "originWebUiAllowed";
    public const string OptionAudioSink = "audioSink";
    public const string OptionGamepad = "gamepad";
    public const string OptionVirtualDisplay = "virtualDisplay";
    public const string OptionLogLevel = "logLevel";
    public const string OptionAuthUser = "authUser";
    public const string OptionAuthPass = "authPass";

    internal sealed class Instance
    {
        public required StreamingHostInstanceContext Context { get; init; }
        /// <summary>Sesión de Windows donde arrancó el host; en un puesto local, la consola de entonces.</summary>
        public required uint SeatSessionId { get; set; }
        public required SunshineManager Manager { get; init; }
        public required StreamingHostCredentials Credentials { get; set; }
        public ProcessIdentity? Process { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public StreamingHostExitKind ExitKind { get; set; }
        public string? LastFault { get; set; }
        public DateTimeOffset? ProbedAt { get; set; }
        public bool Reachable { get; set; }
        public bool Streaming { get; set; }
        public string? HostName { get; set; }
        public string? HostVersion { get; set; }
    }

    /// <summary>Un sondeo vale como reciente: pasado esto, el estado vuelve a ser "sin confirmar".</summary>
    private static readonly TimeSpan ReadinessFreshness = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<Guid, Instance> _instances = new();
    /// <summary>Un turno por sesión: dos StartAsync a la vez no pueden crear dos managers.</summary>
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _startGates = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    /// <summary>Solo pruebas: sustituye la consulta real del estado de la sesión de Windows.</summary>
    private readonly Func<uint, bool>? _sessionSignedIn;
    /// <summary>Solo pruebas: sustituye la consulta real de la sesión activa de la consola.</summary>
    private readonly Func<uint>? _activeConsoleSessionId;
    private volatile bool _initialized;
    private volatile bool _disposed;
    /// <summary>Solo pruebas: managers construidos (debe ser 1 por sesión, también con carreras).</summary>
    private int _createdInstances;

    public SunshineHostProvider() : this(null) { }

    internal SunshineHostProvider(Func<uint, bool>? sessionSignedIn, Func<uint>? activeConsoleSessionId = null)
    {
        _sessionSignedIn = sessionSignedIn;
        _activeConsoleSessionId = activeConsoleSessionId;
    }

    public StreamingHostProviderInfo Info { get; } = new()
    {
        ProviderId = ProviderId,
        DisplayName = "Sunshine",
        ProviderVersion = typeof(SunshineHostProvider).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
        CoreApi = new CoreApiRange("1.0", "1.x"),
        HostName = "sunshine",
        Publisher = "OpenStreamMS",
    };

    public event EventHandler<StreamingHostEvent>? EventRaised;

    public Task<StreamingHostResult> InitializeAsync(StreamingHostInitializeContext context, CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return Task.FromResult(StreamingHostResult.Fail(
                StreamingHostErrorCode.Internal, "El proveedor ya se ha liberado."));

        _initialized = true;
        return Task.FromResult(StreamingHostResult.Ok());
    }

    public Task<StreamingHostResult<StreamingHostCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(StreamingHostResult<StreamingHostCapabilities>.Ok(new StreamingHostCapabilities
        {
            // Una instancia de Sunshine por sesión de Windows: es el host, no el orquestador.
            // MaxInstances cuenta instancias POR SESIÓN; el proveedor puede llevar tantas sesiones
            // como abra el Core (su registro está indexado por SessionId, ver _instances).
            MaxInstances = 1,
            Protocols = StreamingHostProtocols.Both,
            PerInstanceConfiguration = true,
            // sunshine.conf se lee al arrancar: cambiarla exige reiniciar el host.
            DynamicConfiguration = false,
            DynamicPortPlan = true,
            PerInstanceCredentials = true,
            PerInstanceStatePersistence = true,
            ReportsReadyState = true,
            // Sunshine cierra con 1115 cuando el usuario lo apaga desde su panel y con 0 al pedir
            // reinicio o al terminar Windows la sesión; SunshineManager solo cuenta el 0 como
            // reinicio si la sesión del puesto sigue viva con usuario (ver SunshineRunStatus).
            DistinguishesExitKinds = true,
            StructuredEvents = false,
            VirtualDisplayToggle = true,
            GamepadEmulation = true,
            InSessionCapture = true,
            CaptureModes = ["wgc", "remoteidd"],
        }));

    public Task<StreamingHostResult<IReadOnlyList<StreamingHostPortClaim>>> PlanPortsAsync(
        StreamingHostPortRequest request, CancellationToken cancellationToken = default)
    {
        var problem = ValidatePorts(request);
        if (problem is not null)
            return Task.FromResult(StreamingHostResult<IReadOnlyList<StreamingHostPortClaim>>.Fail(StreamingHostErrorCode.ConfigurationFailed, problem));

        var claims = SunshinePorts
            .Claims(
                request.BasePort,
                request.Protocols.HasFlag(StreamingHostProtocols.Moonlight),
                request.Protocols.HasFlag(StreamingHostProtocols.WebRtc),
                request.WebRtcPort,
                request.WebRtcMediaPortMin,
                request.WebRtcMediaPortMax)
            .Select(c => new StreamingHostPortClaim(
                c.Transport == "UDP" ? StreamingHostTransport.Udp : StreamingHostTransport.Tcp,
                c.Range.From,
                c.Range.To,
                c.Purpose))
            .ToList();

        return Task.FromResult(StreamingHostResult<IReadOnlyList<StreamingHostPortClaim>>.Ok(claims));
    }

    public async Task<StreamingHostResult> StartAsync(StreamingHostInstanceContext instance, CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return StreamingHostResult.Fail(StreamingHostErrorCode.Internal, "El proveedor ya se ha liberado.");

        // Dos StartAsync para la misma sesión (monitor + UI) no pueden crear dos managers ni lanzar
        // dos sunshine.exe sobre los mismos puertos. El turno es por sesión, no global.
        var gate = _startGates.GetOrAdd(instance.SessionId, _ => new SemaphoreSlim(1, 1));
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // El contrato no lanza por lo esperable: cancelar un arranque es un resultado, no un fallo.
            return StreamingHostResult.Fail(StreamingHostErrorCode.Cancelled, "Arranque cancelado.");
        }

        try
        {
            // Revalidar dentro del turno: un DisposeAsync concurrente pudo entrar entre el filtro
            // de arriba y la espera, y no queremos registrar un manager después de vaciar el mapa.
            if (_disposed)
                return StreamingHostResult.Fail(StreamingHostErrorCode.Internal, "El proveedor ya se ha liberado.");

            return await StartCoreAsync(instance, allowRestartRetry: true).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private Task<StreamingHostResult> StartCoreAsync(StreamingHostInstanceContext instance, bool allowRestartRetry)
    {
        if (!_initialized)
            return Task.FromResult(StreamingHostResult.Fail(StreamingHostErrorCode.NotInitialized, "El proveedor no se ha inicializado."));

        if (!File.Exists(instance.HostExecutablePath))
            return Task.FromResult(StreamingHostResult.Fail(
                StreamingHostErrorCode.HostNotFound,
                $"sunshine.exe no encontrado en {instance.HostExecutablePath}"));

        var problem = ValidatePorts(instance.Ports);
        if (problem is not null)
            return Task.FromResult(StreamingHostResult.Fail(StreamingHostErrorCode.ConfigurationFailed, problem));

        var existing = _instances.TryGetValue(instance.SessionId, out var tracked) ? tracked : null;

        // sunshine.conf solo se lee al arrancar, y la forma de lanzar (exe, sesión de Windows,
        // SYSTEM, carpetas) tampoco se puede cambiar en caliente: si cambia cualquiera de las dos
        // cosas, el proceso vivo ya no representa esta instancia y hay que relanzarlo.
        if (existing is not null && IsStaleContext(existing.Context, instance))
        {
            try { existing.Manager.Stop(); } catch { }
            _instances.TryRemove(instance.SessionId, out _);
            existing = null;
        }

        if (existing is not null && existing.Process is { } alive && IsSameProcessAlive(alive))
            return Task.FromResult(StreamingHostResult.Ok());   // ya está en marcha: nada que hacer

        try
        {
            var host = existing ?? CreateInstance(instance);

            if (_disposed)
            {
                // El apagado entró mientras esperábamos el turno: no se lanza nada nuevo y se
                // deshace el registro para no dejar un manager que DisposeAsync ya no verá.
                _instances.TryRemove(instance.SessionId, out _);
                return Task.FromResult(StreamingHostResult.Fail(
                    StreamingHostErrorCode.Internal, "El proveedor ya se ha liberado."));
            }

            // En un puesto local la consola activa pudo cambiar mientras el host estaba parado:
            // sin proceso que clasificar, la sesión de arranque se resuelve de nuevo. Con un
            // proceso seguido NO se toca: clasificar su salida necesita la sesión donde arrancó.
            if (host.Process is null)
                host.SeatSessionId = ResolveWindowsSessionId(instance.WindowsSessionId);

            // EnsureRunning es idempotente y barato cuando el host vive: el monitor del Core lo
            // llama cada pocos segundos (ver SunshineManager.EnsureRunning).
            var result = host.Manager.EnsureRunning(host.SeatSessionId);

            if (_disposed)
            {
                // Se lanzó justo cuando el proveedor se liberaba: el proceso es nuestro, se para.
                try { host.Manager.Stop(graceful: false, timeout: TimeSpan.Zero); } catch { }
                _instances.TryRemove(instance.SessionId, out _);
                return Task.FromResult(StreamingHostResult.Fail(
                    StreamingHostErrorCode.Internal, "El proveedor ya se ha liberado."));
            }

            switch (result.Status)
            {
                case SunshineRunStatus.Running:
                case SunshineRunStatus.Started:
                    host.Process = CaptureIdentity(result.Pid);
                    host.StartedAt = host.Process?.StartedAt;
                    host.ExitKind = StreamingHostExitKind.None;
                    Raise(instance.SessionId, StreamingHostEventKind.Started, $"Sunshine PID {result.Pid}");
                    return Task.FromResult(StreamingHostResult.Ok());

                case SunshineRunStatus.UnexpectedExit:
                    host.Process = null;
                    host.ExitKind = StreamingHostExitKind.Crash;
                    host.LastFault = result.Message;
                    Raise(instance.SessionId, StreamingHostEventKind.Crashed, result.Message);
                    return Task.FromResult(StreamingHostResult.Fail(
                        StreamingHostErrorCode.Crashed,
                        result.Message ?? "Sunshine termino por su cuenta.",
                        retryable: true));

                // Lo cerró el usuario desde el panel: relanzarlo sería pelearse con él.
                case SunshineRunStatus.StoppedByUser:
                    host.Process = null;
                    host.ExitKind = StreamingHostExitKind.UserQuit;
                    host.LastFault = result.Message;
                    Raise(instance.SessionId, StreamingHostEventKind.Stopped, result.Message);
                    return Task.FromResult(StreamingHostResult.Fail(
                        StreamingHostErrorCode.StoppedByUser,
                        result.Message ?? "El host se cerro desde su panel.",
                        retryable: false));

                // Reinicio pedido por el usuario: relanzar una vez es lo que el host espera.
                case SunshineRunStatus.RestartRequested:
                    host.ExitKind = StreamingHostExitKind.UserRestart;
                    host.LastFault = result.Message;
                    if (!allowRestartRetry)
                        return Task.FromResult(StreamingHostResult.Fail(
                            StreamingHostErrorCode.StartFailed, result.Message ?? "El host pidio reiniciarse.", retryable: true));
                    return StartCoreAsync(instance, allowRestartRetry: false);

                default:
                    host.LastFault = result.Message;
                    return Task.FromResult(StreamingHostResult.Fail(
                        StreamingHostErrorCode.StartFailed,
                        result.Message ?? "No se pudo lanzar Sunshine.",
                        retryable: true));
            }
        }
        catch (Exception ex)
        {
            return Task.FromResult(StreamingHostResult.Fail(StreamingHostErrorCode.StartFailed, ex.Message, retryable: true));
        }
    }

    public Task<StreamingHostResult<StreamingHostInstanceStatus>> GetStatusAsync(
        Guid sessionId, CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return Task.FromResult(StreamingHostResult<StreamingHostInstanceStatus>.Fail(
                StreamingHostErrorCode.Internal, "El proveedor ya se ha liberado."));

        if (!_instances.TryGetValue(sessionId, out var host))
            return Task.FromResult(StreamingHostResult<StreamingHostInstanceStatus>.Ok(
                new StreamingHostInstanceStatus { SessionId = sessionId, State = StreamingHostRuntimeState.Stopped }));

        if (host.Process is { } identity)
        {
            if (IsSameProcessAlive(identity))
            {
                // "El proceso vive" no es "la sesion sirve": Running exige un sondeo reciente que
                // haya respondido como esta instancia (ver ProbeReadinessAsync).
                var fresh = host.ProbedAt is { } probed && DateTimeOffset.UtcNow - probed < ReadinessFreshness;
                var reachable = fresh && host.Reachable;

                return Task.FromResult(StreamingHostResult<StreamingHostInstanceStatus>.Ok(new StreamingHostInstanceStatus
                {
                    SessionId = sessionId,
                    State = reachable ? StreamingHostRuntimeState.Running : StreamingHostRuntimeState.Degraded,
                    AcceptingClients = reachable,
                    Process = identity,
                    Since = host.StartedAt,
                    Detail = reachable ? null : "Proceso vivo; falta confirmar que acepta clientes.",
                    Endpoints = BuildEndpoints(host.Context),
                }));
            }

            // El proceso ya no existe: o lo paramos nosotros o salió por su cuenta. Clasificar con
            // el código de salida real evita marcar como caída un cierre pedido desde el panel
            // (1115) o un reinicio (0), que es justo lo que StartAsync ya distingue.
            // Si mientras tanto StartAsync ya lanzó OTRO proceso, este estado ya no es el actual:
            // limpiarlo aquí borraría el proceso vivo del registro. Se reevalúa con el nuevo.
            if (host.Process != identity)
                return GetStatusAsync(sessionId, cancellationToken);

            host.Process = null;
            host.Reachable = false;
            if (host.ExitKind == StreamingHostExitKind.None)
            {
                var exitCode = host.Manager.LastExitCode ?? host.Manager.TryReadExitCode();
                host.ExitKind = ClassifyExitKind(
                    exitCode,
                    DateTimeOffset.UtcNow - identity.StartedAt,
                    IsSeatSessionSignedIn(host));
                host.LastFault = host.ExitKind switch
                {
                    StreamingHostExitKind.UserQuit => "Sunshine se cerro desde su panel (exit 1115); no se relanza.",
                    StreamingHostExitKind.UserRestart => "Sunshine pidio reiniciarse desde su panel (exit 0).",
                    _ => SunshineCrashDetector.TryFindRecentFault(
                        host.Context.HostExecutablePath,
                        identity.ProcessId,
                        identity.StartedAt.ToLocalTime().DateTime),
                };
            }
        }

        return Task.FromResult(StreamingHostResult<StreamingHostInstanceStatus>.Ok(new StreamingHostInstanceStatus
        {
            SessionId = sessionId,
            State = host.ExitKind == StreamingHostExitKind.Crash
                ? StreamingHostRuntimeState.Crashed
                : StreamingHostRuntimeState.Stopped,
            ExitKind = host.ExitKind,
            Since = host.StartedAt,
            Detail = host.LastFault,
        }));
    }

    public async Task<StreamingHostResult<StreamingHostReachability>> ProbeReadinessAsync(
        Guid sessionId, CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return StreamingHostResult<StreamingHostReachability>.Fail(
                StreamingHostErrorCode.Internal, "El proveedor ya se ha liberado.");

        if (!_instances.TryGetValue(sessionId, out var host) ||
            host.Process is not { } identity || !IsSameProcessAlive(identity))
        {
            return StreamingHostResult<StreamingHostReachability>.Ok(new StreamingHostReachability
            {
                SessionId = sessionId,
                Reachable = false,
                Detail = "Sunshine no esta corriendo.",
            });
        }

        var cfg = host.Context.Configuration;
        var result = cfg.Protocols.HasFlag(StreamingHostProtocols.Moonlight)
            ? await ProbeGameStreamAsync(host, cancellationToken).ConfigureAwait(false)
            : ProbePanelUnverified(host);

        host.ProbedAt = DateTimeOffset.UtcNow;
        host.Reachable = result.Reachable;
        host.Streaming = result.Streaming;
        host.HostName = result.HostName;
        host.HostVersion = result.HostVersion;

        if (!result.Reachable)
            Raise(sessionId, StreamingHostEventKind.Unhealthy, result.Detail);

        return StreamingHostResult<StreamingHostReachability>.Ok(result);
    }

    /// <summary>
    /// Pregunta lo mismo que un cliente Moonlight (<c>serverinfo</c>) y comprueba que la respuesta
    /// lleva el <c>uniqueid</c> de ESTA instancia: un puerto que contesta no basta, porque otra
    /// instancia (o un proceso ajeno) puede estar escuchando ahí.
    /// </summary>
    private async Task<StreamingHostReachability> ProbeGameStreamAsync(Instance host, CancellationToken ct)
    {
        var basePort = host.Context.Configuration.BasePort;
        var ownId = ReadOwnUniqueId(host);
        if (string.IsNullOrEmpty(ownId))
        {
            // Fail-closed: sin el uniqueid de ESTA instancia no se puede afirmar que el puerto sea
            // suyo, y un puerto que contesta no es prueba de nada (otra instancia, otro proceso).
            return new StreamingHostReachability
            {
                SessionId = host.Context.SessionId,
                Reachable = false,
                Detail = $"No se puede confirmar que el puerto {basePort} sea de esta instancia: " +
                         "falta su uniqueid en sunshine_state.json.",
            };
        }

        var url = $"http://127.0.0.1:{basePort}/serverinfo?uniqueid={Uri.EscapeDataString(ownId)}";

        try
        {
            var xml = await _http.GetStringAsync(url, ct).ConfigureAwait(false);
            var reportedId = Tag(xml, "uniqueid");
            var hostName = Tag(xml, "hostname");
            var appVersion = Tag(xml, "appversion");
            var state = Tag(xml, "state");
            var currentGame = Tag(xml, "currentgame");

            var identityProblem = ProbeIdentityProblem(ownId, reportedId);
            if (identityProblem is not null)
            {
                return new StreamingHostReachability
                {
                    SessionId = host.Context.SessionId,
                    Reachable = false,
                    Detail = $"El puerto {basePort} responde, pero {identityProblem}",
                };
            }

            return new StreamingHostReachability
            {
                SessionId = host.Context.SessionId,
                Reachable = true,
                HostName = hostName,
                HostVersion = appVersion,
                Streaming = (state is not null && !state.EndsWith("FREE", StringComparison.OrdinalIgnoreCase))
                            || (currentGame is not null && currentGame != "0"),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new StreamingHostReachability
            {
                SessionId = host.Context.SessionId,
                Reachable = false,
                Detail = $"Sin respuesta en el puerto {basePort}: {ex.Message}",
            };
        }
    }

    /// <summary>
    /// Sin protocolo Moonlight no hay <c>serverinfo</c> que preguntar y, por tanto, ningún id con el
    /// que probar que el panel es de ESTA instancia. Se declara NO verificable (fail-closed) aunque
    /// el puerto acepte TCP: el contrato reserva "reachable" para una comprobación concluyente.
    /// </summary>
    private static StreamingHostReachability ProbePanelUnverified(Instance host)
    {
        var tcp = ProbePanelTcp(host);
        var panelPort = host.Context.Configuration.BasePort + 1;
        return new StreamingHostReachability
        {
            SessionId = host.Context.SessionId,
            Reachable = false,
            Detail = tcp.Reachable
                ? $"El puerto {panelPort} acepta conexiones, pero solo hay WebRTC: no hay uniqueid con el que verificar que sea esta instancia."
                : tcp.Detail,
        };
    }

    /// <summary>
    /// Solo comprueba que el panel acepte TCP. No prueba identidad: no usar su resultado como
    /// "reachable" del contrato.
    /// </summary>
    private static StreamingHostReachability ProbePanelTcp(Instance host)
    {
        var panelPort = host.Context.Configuration.BasePort + 1;
        try
        {
            using var client = new TcpClient();
            var pending = client.ConnectAsync("127.0.0.1", panelPort);
            if (!pending.Wait(TimeSpan.FromSeconds(3)))
                return Unreachable(host, panelPort, "tiempo de espera agotado");

            return new StreamingHostReachability
            {
                SessionId = host.Context.SessionId,
                Reachable = true,
            };
        }
        catch (Exception ex)
        {
            return Unreachable(host, panelPort, ex.Message);
        }
    }

    /// <summary>
    /// Decide si la respuesta del puerto es de ESTA instancia. Sin los dos identificadores no se
    /// puede afirmar nada: se devuelve el motivo, nunca "vale".
    /// </summary>
    internal static string? ProbeIdentityProblem(string? ownId, string? reportedId)
    {
        if (string.IsNullOrEmpty(ownId))
            return "no se pudo leer el uniqueid de esta instancia.";
        if (string.IsNullOrEmpty(reportedId))
            return "su respuesta no trae uniqueid, asi que no se puede confirmar que sea esta instancia.";
        if (!string.Equals(ownId, reportedId, StringComparison.OrdinalIgnoreCase))
            return $"con otro uniqueid ({reportedId}).";
        return null;
    }

    private static StreamingHostReachability Unreachable(Instance host, int port, string why) =>
        new()
        {
            SessionId = host.Context.SessionId,
            Reachable = false,
            Detail = $"El panel del puerto {port} no responde: {why}.",
        };

    public async Task<StreamingHostResult> StopAsync(
        Guid sessionId, StreamingHostStopOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return StreamingHostResult.Fail(
                StreamingHostErrorCode.Internal, "El proveedor ya se ha liberado.");

        if (cancellationToken.IsCancellationRequested)
            return StreamingHostResult.Fail(StreamingHostErrorCode.Cancelled, "Parada cancelada.");

        var (graceful, timeout) = NormalizeStopOptions(options);
        var gate = _startGates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        var budget = Stopwatch.StartNew();

        // El stop comparte turno con StartAsync: si no, un lanzamiento en vuelo puede dejar el host
        // vivo con el PID borrado (huérfano) o devolver "parado" un proceso que acaba de nacer.
        // El Timeout del contrato es el presupuesto TOTAL, así que también acota esta espera:
        // un StartAsync lento no puede convertir un Stop de 1 s en una espera de decenas de segundos.
        bool entered;
        try
        {
            entered = await gate.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return StreamingHostResult.Fail(StreamingHostErrorCode.Cancelled, "Parada cancelada.");
        }

        if (!entered)
            return StreamingHostResult.Fail(
                StreamingHostErrorCode.Timeout,
                "El turno de la sesión no quedó libre dentro del timeout de parada; el host sigue en marcha.",
                retryable: true);

        try
        {
            if (_disposed)
                return StreamingHostResult.Fail(
                    StreamingHostErrorCode.Internal, "El proveedor ya se ha liberado.");

            // Se decide con el turno ya tomado: así un StartAsync que aún no había registrado la
            // instancia no puede recibir un "parado" que luego contradiga el proceso que lanza.
            if (!_instances.TryGetValue(sessionId, out var host))
                return StreamingHostResult.Ok();   // parar algo que no corre no es un error

            // Con Graceful pide /api/restart y espera a que vuelque el estado antes de matar;
            // sin Graceful (o sin presupuesto) mata ya. El mirror del state se hace en ambos casos.
            var remaining = timeout - budget.Elapsed;
            host.Manager.Stop(graceful, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            host.Process = null;
            host.Reachable = false;
            host.ProbedAt = null;
            host.ExitKind = StreamingHostExitKind.None;   // lo paramos nosotros
            Raise(sessionId, StreamingHostEventKind.Stopped, null);
            return StreamingHostResult.Ok();
        }
        catch (Exception ex)
        {
            return StreamingHostResult.Fail(StreamingHostErrorCode.StopFailed, ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<StreamingHostResult<StreamingHostCredentials>> EnsureCredentialsAsync(
        Guid sessionId, bool rotate, CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return StreamingHostResult<StreamingHostCredentials>.Fail(
                StreamingHostErrorCode.Internal, "El proveedor ya se ha liberado.");

        if (!_instances.TryGetValue(sessionId, out var host))
            return StreamingHostResult<StreamingHostCredentials>.Fail(
                StreamingHostErrorCode.NotInitialized,
                "Hay que arrancar la instancia antes de provisionar credenciales.");

        if (!rotate)
            return StreamingHostResult<StreamingHostCredentials>.Ok(host.Credentials);

        if (cancellationToken.IsCancellationRequested)
            return StreamingHostResult<StreamingHostCredentials>.Fail(
                StreamingHostErrorCode.Cancelled, "Rotacion cancelada.");

        // La rotación comparte turno con el arranque: si no, el manager podría provisionar la
        // pareja vieja justo después de escribir la nueva y la rotación se perdería.
        var gate = _startGates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return StreamingHostResult<StreamingHostCredentials>.Fail(
                StreamingHostErrorCode.Cancelled, "Rotacion cancelada.");
        }

        try
        {
            if (_disposed)
                return StreamingHostResult<StreamingHostCredentials>.Fail(
                    StreamingHostErrorCode.Internal, "El proveedor ya se ha liberado.");

            // Entre la lectura inicial y el turno pudo cambiar el contexto y sustituirse la instancia.
            // Rotar sobre la vieja dejaría al manager nuevo con la pareja anterior: se revalida aquí.
            if (!_instances.TryGetValue(sessionId, out host))
                return StreamingHostResult<StreamingHostCredentials>.Fail(
                    StreamingHostErrorCode.NotInitialized,
                    "La instancia ya no está registrada; no hay credenciales que rotar.");

            var generated = SunshineConfigurator.GenerateCredentials();
            SunshineConfigurator.WriteCredentials(host.Context.HostExecutablePath, generated);
            var credentials = new StreamingHostCredentials(generated.Username, generated.PlainPassword);
            // Sunshine solo lee --creds al arrancar: la rotacion entra en vigor con el proximo
            // arranque. El manager guarda la pareja para ese arranque y deja de dar por buena la
            // configuracion anterior, de modo que el proximo EnsureRunning la reprovisiona.
            host.Credentials = credentials;
            host.Manager.UpdateCredentials(generated);
            // El backup es lo que restaura el siguiente arranque: si se queda con la vieja, la
            // rotacion se deshace sola al primer reinicio del servicio.
            host.Manager.SyncStateToBackup();
            return StreamingHostResult<StreamingHostCredentials>.Ok(credentials);
        }
        catch (Exception ex)
        {
            return StreamingHostResult<StreamingHostCredentials>.Fail(
                StreamingHostErrorCode.CredentialsFailed, ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<StreamingHostResult> FlushStateAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return Task.FromResult(StreamingHostResult.Fail(
                StreamingHostErrorCode.Internal, "El proveedor ya se ha liberado."));

        if (!_instances.TryGetValue(sessionId, out var host))
            return Task.FromResult(StreamingHostResult.Ok());

        try
        {
            host.Manager.FlushStateMirror();
            return Task.FromResult(StreamingHostResult.Ok());
        }
        catch (Exception ex)
        {
            return Task.FromResult(StreamingHostResult.Fail(StreamingHostErrorCode.Internal, ex.Message));
        }
    }
    public Task<StreamingHostResult<StreamingHostDiagnostics>> GetDiagnosticsAsync(
        Guid sessionId, CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return Task.FromResult(StreamingHostResult<StreamingHostDiagnostics>.Fail(
                StreamingHostErrorCode.Internal, "El proveedor ya se ha liberado."));

        if (!_instances.TryGetValue(sessionId, out var host))
            return Task.FromResult(StreamingHostResult<StreamingHostDiagnostics>.Fail(
                StreamingHostErrorCode.NotInitialized, "Instancia no registrada en el proveedor."));

        var problems = new List<string>();
        var props = new Dictionary<string, string>
        {
            ["pid"] = host.Process?.ProcessId.ToString() ?? "0",
            ["basePort"] = host.Context.Configuration.BasePort.ToString(),
            ["protocols"] = host.Context.Configuration.Protocols.ToString(),
            ["acceptingClients"] = host.Reachable ? "si" : "no",
        };

        if (host.Process is not null && !IsSameProcessAlive(host.Process.Value))
            problems.Add($"El proceso PID {host.Process.Value.ProcessId} ya no existe.");
        if (host.LastFault is not null)
            problems.Add(host.LastFault);
        if (host.ProbedAt is null)
            problems.Add("Todavia no se ha sondeado la disponibilidad.");

        var exe = host.Context.HostExecutablePath;
        var version = TryFileVersion(exe);
        // Sunshine escribe el log en la carpeta config, junto a sunshine.conf (SunshineManager.SunshineLogPath).
        var logPath = Path.Combine(Path.GetDirectoryName(exe)!, "config", "sunshine.log");

        return Task.FromResult(StreamingHostResult<StreamingHostDiagnostics>.Ok(new StreamingHostDiagnostics
        {
            Summary = $"Sunshine {(host.Process is null ? "parado" : $"PID {host.Process.Value.ProcessId}")}" +
                      $" en el puerto {host.Context.Configuration.BasePort}" +
                      (host.Reachable ? ", aceptando clientes" : ", sin confirmar"),
            LogPath = File.Exists(logPath) ? logPath : null,
            Version = version,
            Problems = problems,
            Properties = props,
        }));
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
            return ValueTask.CompletedTask;

        // Terminal de verdad: a partir de aquí ningún método público vuelve a crear managers ni
        // usa el HttpClient liberado. EventRaised deja de dispararse durante el apagado.
        _disposed = true;
        EventRaised = null;

        // Desregistrar mientras se para: un StartAsync en vuelo que termine después verá
        // _disposed y parará su propio proceso (StartCoreAsync), así que no queda huérfano.
        foreach (var sessionId in new List<Guid>(_instances.Keys))
        {
            if (_instances.TryRemove(sessionId, out var host))
            {
                try { host.Manager.Stop(); } catch { /* apagando el servicio: no hay a quien avisar */ }
            }
        }

        _startGates.Clear();
        _http.Dispose();
        return ValueTask.CompletedTask;
    }

    // ---------------------------------------------------------------- construcción

    private Instance CreateInstance(StreamingHostInstanceContext context)
    {
        var credentials = ReadCredentials(context);
        bool isLocalSeat = context.WindowsSessionId == 0;
        uint seatSessionId = ResolveWindowsSessionId(context.WindowsSessionId);

        var manager = new SunshineManager(
            context.HostExecutablePath,
            vddEnabled: IsEnabled(context.Configuration, OptionVirtualDisplay, false),
            BuildConfig(context.Configuration),
            new SunshineConfigurator.SunshineCredentials(credentials.Username, credentials.PlainPassword),
            envOverrides: null,
            statePersistPath: Path.Combine(context.StateDirectory, "sunshine_state.json"),
            stateAliasPath: null,
            runAsSystem: context.RunAsSystem,
            // La unicidad de uniqueid entre sesiones la garantiza hoy el Core, que es el unico que
            // ve todas (StreamSessionService.UniqueIdTakenByOther). Este contrato aun no puede
            // transportar esa comprobacion (y un callback no cruza un limite de proceso), asi que
            // NO se puede retirar la del Core hasta que el contexto lleve los ids reservados.
            uniqueIdTaken: null,
            sessionSignedIn: id => IsSessionSignedIn(id, isLocalSeat));

        var instance = new Instance
        {
            Context = context,
            SeatSessionId = seatSessionId,
            Manager = manager,
            Credentials = credentials,
        };

        Interlocked.Increment(ref _createdInstances);
        _instances[context.SessionId] = instance;
        return instance;
    }

    /// <summary>
    /// Solo pruebas: registra la instancia sin lanzar el host (el manager no toca procesos hasta
    /// EnsureRunning). Permite probar credenciales, diagnóstico y estado sin un sunshine.exe real.
    /// </summary>
    internal Instance RegisterInstanceForTests(StreamingHostInstanceContext context) => CreateInstance(context);

    /// <summary>Solo pruebas: managers construidos por este proveedor (debe ser 1 por sesión).</summary>
    internal int CreatedInstanceCount => Volatile.Read(ref _createdInstances);

    internal int RegisteredInstanceCount => _instances.Count;

    /// <summary>Solo pruebas: sesión de arranque registrada para una sesión del Core.</summary>
    internal uint? SeatSessionIdForTests(Guid sessionId) =>
        _instances.TryGetValue(sessionId, out var host) ? host.SeatSessionId : null;

    private static StreamingHostCredentials ReadCredentials(StreamingHostInstanceContext context)
    {
        var user = context.Configuration.Options.GetValueOrDefault(OptionAuthUser);
        var pass = context.Configuration.Options.GetValueOrDefault(OptionAuthPass);
        if (!string.IsNullOrEmpty(user) && !string.IsNullOrEmpty(pass))
            return new StreamingHostCredentials(user!, pass!);

        var generated = SunshineConfigurator.GenerateCredentials();
        return new StreamingHostCredentials(generated.Username, generated.PlainPassword);
    }

    private static SunshineConfigurator.SunshineConfig BuildConfig(StreamingHostConfiguration cfg)
    {
        var protocols = cfg.Protocols;
        var moonlight = protocols.HasFlag(StreamingHostProtocols.Moonlight);
        var webrtc = protocols.HasFlag(StreamingHostProtocols.WebRtc);

        var protocolValue = webrtc && moonlight ? "both"
            : webrtc ? "webrtc"
            : moonlight ? "moonlight"
            : null;

        int? logLevel = int.TryParse(cfg.Options.GetValueOrDefault(OptionLogLevel), out var parsed) ? parsed : null;

        return new SunshineConfigurator.SunshineConfig(
            StreamPort: cfg.BasePort,
            Name: cfg.PublishedName,
            Capture: cfg.Options.GetValueOrDefault(OptionCapture),
            Encoder: cfg.Options.GetValueOrDefault(OptionEncoder),
            OutputName: cfg.Options.GetValueOrDefault(OptionOutputName),
            OriginWebUiAllowed: cfg.Options.GetValueOrDefault(OptionOriginWebUiAllowed),
            AudioSink: cfg.Options.GetValueOrDefault(OptionAudioSink),
            // Las claves WebRTC solo se escriben si el protocolo las pide: un Sunshine sin el parche
            // las rechazaria con avisos de opcion desconocida.
            StreamProtocol: webrtc ? protocolValue : null,
            WebRtcPort: webrtc ? cfg.WebRtcPort : 0,
            WebRtcMediaPortMin: webrtc ? cfg.WebRtcMediaPortMin : 0,
            WebRtcMediaPortMax: webrtc ? cfg.WebRtcMediaPortMax : 0,
            MinLogLevel: logLevel,
            Gamepad: cfg.Options.GetValueOrDefault(OptionGamepad));
    }

    private static bool IsEnabled(StreamingHostConfiguration cfg, string key, bool fallback) =>
        bool.TryParse(cfg.Options.GetValueOrDefault(key), out var value) ? value : fallback;

    // ---------------------------------------------------------------- utilidades

    /// <summary>Huella de todo lo que acaba en <c>sunshine.conf</c> (o de él depende).</summary>
    private static string ConfigurationSignature(StreamingHostConfiguration cfg)
    {
        var options = string.Join(";", cfg.Options.OrderBy(o => o.Key, StringComparer.Ordinal)
            .Select(o => $"{o.Key}={o.Value}"));
        return $"{cfg.PublishedName}|{cfg.Protocols}|{cfg.BasePort}|{cfg.WebRtcPort}|{cfg.WebRtcMediaPortMin}-{cfg.WebRtcMediaPortMax}|{options}";
    }

    /// <summary>
    /// Huella de lo que decide CÓMO se lanza el host y que no viaja en <c>sunshine.conf</c>:
    /// ejecutable, sesión de Windows, si corre como SYSTEM, usuario y carpetas. Un manager
    /// construido con otro de estos valores no vale para la instancia que pide el Core.
    /// </summary>
    private static string LaunchSignature(StreamingHostInstanceContext ctx) =>
        string.Join("|",
            ctx.HostExecutablePath,
            ctx.InstanceDirectory,
            ctx.StateDirectory,
            ctx.WindowsSessionId,
            ctx.RunAsSystem,
            ctx.RunAsUser ?? "",
            ctx.RunAsDomain ?? "");

    /// <summary>
    /// true si lo que pide el Core ya no es lo que representa la instancia viva (configuración o
    /// forma de lanzarla). Las rutas de Windows no distinguen mayúsculas.
    /// </summary>
    internal static bool IsStaleContext(StreamingHostInstanceContext current, StreamingHostInstanceContext requested) =>
        ConfigurationSignature(current.Configuration) != ConfigurationSignature(requested.Configuration) ||
        !string.Equals(LaunchSignature(current), LaunchSignature(requested), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Traduce el código de salida real al tipo de cierre del contrato. Sin código (proceso
    /// adoptado tras reiniciar el servicio) o con uno anómalo sigue contando como caída.
    /// </summary>
    internal static StreamingHostExitKind ClassifyExitKind(
        int? exitCode, TimeSpan uptime, bool sessionStillSignedIn) =>
        SunshineManager.ClassifyExit(exitCode, uptime, sessionStillSignedIn) switch
        {
            SunshineRunStatus.StoppedByUser => StreamingHostExitKind.UserQuit,
            SunshineRunStatus.RestartRequested => StreamingHostExitKind.UserRestart,
            _ => StreamingHostExitKind.Crash,
        };

    /// <summary>
    /// 0 en el contexto significa "la sesión de consola": se resuelve a la sesión activa real
    /// al crear la instancia y otra vez al arrancar cuando no hay ningún proceso seguido, que es
    /// la sesión donde arranca el puesto local.
    /// </summary>
    private uint ResolveWindowsSessionId(uint windowsSessionId) =>
        windowsSessionId != 0 ? windowsSessionId : ActiveConsoleSessionId();

    private uint ActiveConsoleSessionId() =>
        (_activeConsoleSessionId ?? ConsoleSession.GetActiveSessionId)();

    private bool IsSeatSessionSignedIn(Instance host) =>
        IsSessionSignedIn(host.SeatSessionId, isLocalSeat: host.Context.WindowsSessionId == 0);

    /// <summary>
    /// Un puesto local solo cuenta como iniciado si su sesión de arranque sigue siendo la consola
    /// activa; si la consola cambió de usuario, la sesión donde arrancó ya no es el puesto.
    /// </summary>
    private bool IsSessionSignedIn(uint startSessionId, bool isLocalSeat) =>
        WindowsSessionProbe.IsSeatSessionSignedIn(
            startSessionId,
            isLocalSeat,
            _sessionSignedIn ?? WindowsSessionProbe.IsUserSignedIn,
            ActiveConsoleSessionId);

    /// <summary>Un cierre limpio nunca debe bloquear el apagado del servicio más que esto.</summary>
    private static readonly TimeSpan MaxStopTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Normaliza <see cref="StreamingHostStopOptions"/>: el contrato promete 10 s por defecto, un
    /// timeout negativo no tiene sentido y uno enorme no puede colgar el apagado del servicio.
    /// Un timeout de cero significa "no esperes": se mata directamente.
    /// </summary>
    internal static (bool Graceful, TimeSpan Timeout) NormalizeStopOptions(StreamingHostStopOptions? options)
    {
        if (options is null)
            return (true, TimeSpan.FromSeconds(10));

        var timeout = options.Timeout;
        if (timeout < TimeSpan.Zero) timeout = TimeSpan.Zero;
        if (timeout > MaxStopTimeout) timeout = MaxStopTimeout;
        return (options.Graceful && timeout > TimeSpan.Zero, timeout);
    }

    private static string? ValidatePorts(StreamingHostPortRequest ports)
    {
        if (ports.BasePort - 5 < 1024 || ports.BasePort + 21 > 65535)
            return $"Puerto base {ports.BasePort} fuera de rango (se necesitan {ports.BasePort - 5}-{ports.BasePort + 21}).";
        if (ports.Protocols.HasFlag(StreamingHostProtocols.WebRtc))
        {
            if (ports.WebRtcPort is < 1024 or > 65535)
                return $"Puerto de senalizacion WebRTC invalido: {ports.WebRtcPort}.";
            if (ports.WebRtcMediaPortMin is < 1024 or > 65535 || ports.WebRtcMediaPortMax is < 1024 or > 65535)
                return "Rango de media WebRTC fuera de rango.";
            if (ports.WebRtcMediaPortMin > ports.WebRtcMediaPortMax)
                return "Rango de media WebRTC vacio.";
        }
        return null;
    }

    private static IReadOnlyList<StreamingHostEndpoint> BuildEndpoints(StreamingHostInstanceContext context)
    {
        var cfg = context.Configuration;
        return SunshinePorts
            .Claims(
                cfg.BasePort,
                cfg.Protocols.HasFlag(StreamingHostProtocols.Moonlight),
                cfg.Protocols.HasFlag(StreamingHostProtocols.WebRtc),
                cfg.WebRtcPort,
                cfg.WebRtcMediaPortMin,
                cfg.WebRtcMediaPortMax)
            .Select(c => new StreamingHostEndpoint(
                c.Transport == "UDP" ? StreamingHostTransport.Udp : StreamingHostTransport.Tcp,
                c.Range.From,
                c.Range.To,
                c.Purpose))
            .ToList();
    }

    private static ProcessIdentity? CaptureIdentity(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            using var process = Process.GetProcessById(pid);
            return new ProcessIdentity(process.Id, new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero));
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private static bool IsSameProcessAlive(ProcessIdentity identity)
    {
        try
        {
            using var process = Process.GetProcessById(identity.ProcessId);
            if (process.HasExited) return false;
            // PID reciclado: el numero existe pero es otro proceso. Solo la hora de arranque los distingue.
            return process.StartTime.ToUniversalTime() == identity.StartedAt.UtcDateTime;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>
    /// Lee el <c>uniqueid</c> del state file ACTIVO del host: el que está junto al ejecutable
    /// (<c>config/sunshine_state.json</c>), el mismo que usa <see cref="SunshineManager"/>.
    /// </summary>
    private static string? ReadOwnUniqueId(Instance host)
    {
        try
        {
            var stateFile = Path.Combine(
                Path.GetDirectoryName(host.Context.HostExecutablePath)!, "config", "sunshine_state.json");
            return SunshineManager.ReadUniqueId(stateFile);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryFileVersion(string path)
    {
        try { return FileVersionInfo.GetVersionInfo(path).FileVersion; }
        catch { return null; }
    }

    /// <summary>Lee un elemento del XML de <c>serverinfo</c> sin depender de la forma del documento.</summary>
    private static string? Tag(string xml, string tag)
    {
        var match = Regex.Match(xml, $"<{Regex.Escape(tag)}>(.*?)</{Regex.Escape(tag)}>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private void Raise(Guid sessionId, StreamingHostEventKind kind, string? detail)
    {
        if (_disposed) return;   // ya no hay proveedor a quien escuchar

        try
        {
            EventRaised?.Invoke(this, new StreamingHostEvent
            {
                SessionId = sessionId,
                Kind = kind,
                Detail = detail,
            });
        }
        catch
        {
            // Un suscriptor que falla no puede tumbar al proveedor ni al host.
        }
    }
}