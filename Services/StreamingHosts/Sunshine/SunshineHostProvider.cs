using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using OpenStreamMS.Core.Api;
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

    private sealed class Instance
    {
        public required StreamingHostInstanceContext Context { get; init; }
        public required SunshineManager Manager { get; init; }
        public required StreamingHostCredentials Credentials { get; init; }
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
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private volatile bool _initialized;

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
        _initialized = true;
        return Task.FromResult(StreamingHostResult.Ok());
    }

    public Task<StreamingHostResult<StreamingHostCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(StreamingHostResult<StreamingHostCapabilities>.Ok(new StreamingHostCapabilities
        {
            // Una instancia de Sunshine por sesión de Windows: es el host, no el orquestador.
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
            // reinicio; SunshineManager ya los separa de una caída (ver SunshineRunStatus).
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

    public Task<StreamingHostResult> StartAsync(StreamingHostInstanceContext instance, CancellationToken cancellationToken = default) =>
        StartCoreAsync(instance, allowRestartRetry: true);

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

        // sunshine.conf solo se lee al arrancar: si cambió algo de lo que va en el fichero, el
        // proceso vivo ya no representa esta configuración y hay que relanzarlo.
        if (existing is not null &&
            ConfigurationSignature(existing.Context.Configuration) != ConfigurationSignature(instance.Configuration))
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

            // EnsureRunning es idempotente y barato cuando el host vive: el monitor del Core lo
            // llama cada pocos segundos (ver SunshineManager.EnsureRunning).
            var result = host.Manager.EnsureRunning(instance.WindowsSessionId);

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

            // El proceso ya no existe: o lo paramos nosotros o salió por su cuenta.
            host.Process = null;
            host.Reachable = false;
            if (host.ExitKind == StreamingHostExitKind.None)
            {
                var fault = SunshineCrashDetector.TryFindRecentFault(
                    host.Context.HostExecutablePath,
                    identity.ProcessId,
                    identity.StartedAt.ToLocalTime().DateTime);
                host.LastFault = fault;
                host.ExitKind = StreamingHostExitKind.Crash;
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
            : ProbePanelTcp(host);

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
        var url = $"http://127.0.0.1:{basePort}/serverinfo?uniqueid={Uri.EscapeDataString(ownId ?? "osms-probe")}";

        try
        {
            var xml = await _http.GetStringAsync(url, ct).ConfigureAwait(false);
            var reportedId = Tag(xml, "uniqueid");
            var hostName = Tag(xml, "hostname");
            var appVersion = Tag(xml, "appversion");
            var state = Tag(xml, "state");
            var currentGame = Tag(xml, "currentgame");

            if (!string.IsNullOrEmpty(ownId) && !string.IsNullOrEmpty(reportedId) &&
                !string.Equals(ownId, reportedId, StringComparison.OrdinalIgnoreCase))
            {
                return new StreamingHostReachability
                {
                    SessionId = host.Context.SessionId,
                    Reachable = false,
                    Detail = $"El puerto {basePort} responde, pero con otro uniqueid ({reportedId}).",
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
    /// Sin protocolo Moonlight no hay <c>serverinfo</c> que preguntar: lo único honesto que se puede
    /// afirmar es que el panel escucha. <see cref="StreamingHostReachability.Streaming"/> queda en
    /// false porque este modo no lo informa.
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

    private static StreamingHostReachability Unreachable(Instance host, int port, string why) =>
        new()
        {
            SessionId = host.Context.SessionId,
            Reachable = false,
            Detail = $"El panel del puerto {port} no responde: {why}.",
        };

    public Task<StreamingHostResult> StopAsync(
        Guid sessionId, StreamingHostStopOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (!_instances.TryGetValue(sessionId, out var host))
            return Task.FromResult(StreamingHostResult.Ok());   // parar algo que no corre no es un error

        try
        {
            // Stop() ya pide /api/restart y espera a que vuelque el estado antes de matar.
            host.Manager.Stop();
            host.Process = null;
            host.Reachable = false;
            host.ProbedAt = null;
            host.ExitKind = StreamingHostExitKind.None;   // lo paramos nosotros
            Raise(sessionId, StreamingHostEventKind.Stopped, null);
            return Task.FromResult(StreamingHostResult.Ok());
        }
        catch (Exception ex)
        {
            return Task.FromResult(StreamingHostResult.Fail(StreamingHostErrorCode.StopFailed, ex.Message));
        }
    }

    public Task<StreamingHostResult<StreamingHostCredentials>> EnsureCredentialsAsync(
        Guid sessionId, bool rotate, CancellationToken cancellationToken = default)
    {
        if (!_instances.TryGetValue(sessionId, out var host))
            return Task.FromResult(StreamingHostResult<StreamingHostCredentials>.Fail(
                StreamingHostErrorCode.NotInitialized,
                "Hay que arrancar la instancia antes de provisionar credenciales."));

        if (!rotate)
            return Task.FromResult(StreamingHostResult<StreamingHostCredentials>.Ok(host.Credentials));

        try
        {
            var generated = SunshineConfigurator.GenerateCredentials();
            SunshineConfigurator.WriteCredentials(host.Context.HostExecutablePath, generated);
            var credentials = new StreamingHostCredentials(generated.Username, generated.PlainPassword);
            // Sunshine solo lee --creds al arrancar: la rotacion entra en vigor con el proximo arranque.
            return Task.FromResult(StreamingHostResult<StreamingHostCredentials>.Ok(credentials));
        }
        catch (Exception ex)
        {
            return Task.FromResult(StreamingHostResult<StreamingHostCredentials>.Fail(
                StreamingHostErrorCode.CredentialsFailed, ex.Message));
        }
    }

    public Task<StreamingHostResult> FlushStateAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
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
        var logPath = Path.Combine(Path.GetDirectoryName(exe)!, "log", "sunshine.log");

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
        foreach (var host in _instances.Values)
        {
            try { host.Manager.Stop(); } catch { /* apagando el servicio: no hay a quien avisar */ }
        }
        _instances.Clear();
        _http.Dispose();
        return ValueTask.CompletedTask;
    }

    // ---------------------------------------------------------------- construcción

    private Instance CreateInstance(StreamingHostInstanceContext context)
    {
        var credentials = ReadCredentials(context);

        var manager = new SunshineManager(
            context.HostExecutablePath,
            vddEnabled: IsEnabled(context.Configuration, OptionVirtualDisplay, false),
            BuildConfig(context.Configuration),
            new SunshineConfigurator.SunshineCredentials(credentials.Username, credentials.PlainPassword),
            envOverrides: null,
            statePersistPath: Path.Combine(context.StateDirectory, "sunshine_state.json"),
            stateAliasPath: null,
            runAsSystem: context.RunAsSystem,
            uniqueIdTaken: null);   // el Core es el unico que ve todas las sesiones y ya lo comprueba

        var instance = new Instance
        {
            Context = context,
            Manager = manager,
            Credentials = credentials,
        };

        _instances[context.SessionId] = instance;
        return instance;
    }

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

    private static string? ReadOwnUniqueId(Instance host)
    {
        try
        {
            var stateFile = Path.Combine(host.Context.InstanceDirectory, "config", "sunshine_state.json");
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