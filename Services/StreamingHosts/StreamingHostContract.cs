namespace OpenStreamMS.Services.StreamingHosts;

/// <summary>
/// Protocolos que un host de streaming sabe servir. El Core los mapea a <c>StreamProtocol</c>.
/// </summary>
[Flags]
public enum StreamingHostProtocols
{
    None      = 0,
    Moonlight = 1,
    WebRtc    = 2,
    Both      = Moonlight | WebRtc,
}

/// <summary>
/// Estado del runtime del host para UNA instancia. <see cref="Running"/> solo se usa cuando el host
/// ya acepta conexiones (si el proveedor no sabe comprobarlo, lo declara en
/// <see cref="StreamingHostCapabilities.ReportsReadyState"/> y usa <see cref="Degraded"/> mientras
/// el proceso vive pero la comprobación no es concluyente).
/// </summary>
public enum StreamingHostRuntimeState
{
    /// <summary>Recién cargado: todavía no se ha inicializado.</summary>
    NotInitialized,
    Stopped,
    Starting,
    Running,
    /// <summary>Proceso vivo pero sin servicio (o sin poder confirmar que lo haya).</summary>
    Degraded,
    Stopping,
    /// <summary>El proceso salió por su cuenta (ver <see cref="StreamingHostInstanceStatus.Detail"/>).</summary>
    Crashed,
    Error,
}

public enum StreamingHostEventKind
{
    Started,
    Stopped,
    Crashed,
    Unhealthy,
    ClientConnected,
    ClientDisconnected,
    ControllerAdded,
    ControllerRemoved,
    PairingChanged,
    ConfigurationChanged,
}

/// <summary>
/// Categorías de error estructuradas: permiten al Core distinguir un fallo del proveedor de uno
/// del host que envuelve, sin mirar el texto del mensaje.
/// </summary>
public enum StreamingHostErrorCode
{
    None,
    /// <summary>El proveedor no soporta la versión de contrato del Core (o al revés).</summary>
    Compatibility,
    NotInitialized,
    /// <summary>Falta un binario, driver o servicio del que depende el host.</summary>
    DependencyMissing,
    HostNotFound,
    StartFailed,
    StopFailed,
    ConfigurationFailed,
    CredentialsFailed,
    PortUnavailable,
    Unhealthy,
    Crashed,
    /// <summary>
    /// El host declinó arrancar porque el usuario lo cerró a propósito (desde su panel o bandeja).
    /// El Core lo trata como "detener la sesión", nunca como fallo que haya que relanzar.
    /// </summary>
    StoppedByUser,
    Timeout,
    Cancelled,
    /// <summary>La operación existe en el contrato pero este host no la soporta.</summary>
    NotSupported,
    Internal,
}

/// <summary>Nivel de log del Core que el host debe respetar al escribir su propio log.</summary>
public enum StreamingHostLogLevel
{
    Trace,
    Debug,
    Info,
    Warning,
    Error,
}

public enum StreamingHostTransport
{
    Tcp,
    Udp,
}

/// <summary>
/// Rango de versiones de contrato del Core que declara un proveedor. Compara major/minor;
/// un <paramref name="MaxVersion"/> no numérico (p. ej. "1.x") deja el máximo abierto.
/// </summary>
public sealed record CoreApiRange(string MinVersion, string? MaxVersion = null)
{
    public bool IsCompatible(string coreVersion)
    {
        if (!TryParse(MinVersion, out var min) || !TryParse(coreVersion, out var core))
            return false;

        if (Compare(core, min) < 0)
            return false;

        if (MaxVersion is null)
            return true;

        if (!TryParse(MaxVersion, out var max))
            return core.Major == min.Major;   // "1.x": abierto dentro de la misma major

        return Compare(core, max) <= 0;
    }

    private static int Compare((int Major, int Minor) a, (int Major, int Minor) b) =>
        a.Major != b.Major ? a.Major.CompareTo(b.Major) : a.Minor.CompareTo(b.Minor);

    private static bool TryParse(string? text, out (int Major, int Minor) version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var parts = text.Trim().TrimStart('v', 'V').Split('.', 3);
        if (parts.Length == 0 || !int.TryParse(parts[0], out var major)) return false;
        var minor = 0;
        if (parts.Length > 1 && !int.TryParse(parts[1], out minor)) return false;

        version = (major, minor);
        return true;
    }
}

/// <summary>Qué es el proveedor, qué host envuelve y con qué contrato habla.</summary>
public sealed record StreamingHostProviderInfo
{
    /// <summary>Identificador estable, minúsculas (p. ej. <c>sunshine</c>, <c>apollo</c>).</summary>
    public required string ProviderId { get; init; }
    public required string DisplayName { get; init; }
    public required string ProviderVersion { get; init; }
    public required CoreApiRange CoreApi { get; init; }
    /// <summary>Host que envuelve: <c>sunshine</c>, <c>apollo</c>…</summary>
    public string? HostName { get; init; }
    public string? HostVersion { get; init; }
    public string? Publisher { get; init; }
}

/// <summary>
/// Lo que el proveedor declara saber hacer. El Core activa o desactiva funciones según esto
/// en vez de asumir que todos los hosts se comportan igual.
/// </summary>
public sealed record StreamingHostCapabilities
{
    /// <summary>
    /// Instancias simultáneas que el proveedor mantiene por cada sesión de OpenStreamMS
    /// (<see cref="StreamingHostInstanceContext.SessionId"/>, que el Core asocia a una sesión de
    /// Windows). 1 = un host por sesión (Sunshine: un proceso por sesión); cuántas sesiones
    /// simultáneas hay no lo limita este campo, lo decide el Core.
    /// </summary>
    public int MaxInstances { get; init; } = 1;

    public StreamingHostProtocols Protocols { get; init; } = StreamingHostProtocols.Moonlight;

    /// <summary>Cada instancia tiene su propia configuración y su propio state file.</summary>
    public bool PerInstanceConfiguration { get; init; } = true;

    /// <summary>La configuración se aplica en caliente, sin reiniciar el host.</summary>
    public bool DynamicConfiguration { get; init; }

    /// <summary>El proveedor sabe qué puertos necesita una instancia para un puerto base.</summary>
    public bool DynamicPortPlan { get; init; }

    /// <summary>El proveedor gestiona credenciales del panel y emparejamientos.</summary>
    public bool PerInstanceCredentials { get; init; }

    /// <summary>El proveedor conserva el estado de emparejamiento entre reinstalaciones.</summary>
    public bool PerInstanceStatePersistence { get; init; }

    /// <summary>
    /// <see cref="StreamingHostRuntimeState.Running"/> implica "acepta conexiones", no solo
    /// "el proceso existe". Lo cumple quien publica un evento de listo o sondea su propio endpoint.
    /// Ese sondeo debe comprobar que responde ESTA instancia (su identidad), no un puerto cualquiera.
    /// </summary>
    public bool ReportsReadyState { get; init; }

    /// <summary>
    /// El host distingue un cierre pedido por el usuario (su panel o bandeja) de una caída.
    /// Sin esto el Core trataría cualquier salida como caída y relanzaría lo que el usuario cerró.
    /// </summary>
    public bool DistinguishesExitKinds { get; init; }

    /// <summary>Publica eventos estructurados (clientes, mandos) en vez de dejar que el Core lea el log.</summary>
    public bool StructuredEvents { get; init; }

    public bool VirtualDisplayToggle { get; init; }

    /// <summary>Emula mandos virtuales con el tipo configurable (auto/x360/ds4).</summary>
    public bool GamepadEmulation { get; init; }

    /// <summary>Captura dentro de sesiones RDP/servidas, no solo en el escritorio de consola.</summary>
    public bool InSessionCapture { get; init; }

    /// <summary>Modos de captura que entiende el host (<c>wgc</c>, <c>ddx</c>, <c>remoteidd</c>…).</summary>
    public IReadOnlyCollection<string> CaptureModes { get; init; } = [];
}

/// <summary>Puertos que una instancia ocupa en exclusiva, ya resueltos por el proveedor.</summary>
public sealed record StreamingHostPortClaim(StreamingHostTransport Transport, int FromPort, int ToPort, string Purpose);

/// <summary>
/// Datos que el Core pasa al proveedor para que calcule los puertos de una instancia.
/// El Core conserva la asignación global (es el único que ve todas las sesiones).
/// </summary>
public sealed record StreamingHostPortRequest(
    int BasePort,
    StreamingHostProtocols Protocols,
    int WebRtcPort = 0,
    int WebRtcMediaPortMin = 0,
    int WebRtcMediaPortMax = 0);

public sealed record StreamingHostEndpoint(StreamingHostTransport Transport, int FromPort, int ToPort, string Purpose);

/// <summary>
/// Identidad de un proceso: PID + hora de arranque que reporta el sistema operativo.
/// <para>
/// Un PID solo no identifica nada: Windows recicla PIDs, y un proceso viejo muerto cuyo PID
/// ahora pertenece a otro haría creer al monitor que el host sigue vivo. La hora de arranque
/// tiene que ser la que da el SO (<c>Process.StartTime</c>), nunca la que registramos nosotros
/// al lanzarlo: una marca tomada al lanzar no puede discrepar de la de un PID reciclado.
/// </para>
/// </summary>
public readonly record struct ProcessIdentity(int ProcessId, DateTimeOffset StartedAt)
{
    /// <summary>true si ese PID y esa hora de arranque nombran exactamente esta instancia.</summary>
    public bool Matches(int processId, DateTimeOffset startedAt) =>
        ProcessId == processId && StartedAt == startedAt;

    public override string ToString() => $"PID {ProcessId} @ {StartedAt:O}";
}

/// <summary>
/// Por qué dejó de correr el host. El Core lo usa para no reabrir lo que el usuario cerró.
/// </summary>
public enum StreamingHostExitKind
{
    None,
    /// <summary>Cerrado desde el propio panel o bandeja del host: no relanzar.</summary>
    UserQuit,
    /// <summary>Reinicio pedido desde el panel del host: relanzar sin contar como caída.</summary>
    UserRestart,
    /// <summary>Salida no solicitada o desconocida: relanzar contando intentos.
    Crash,
}

/// <summary>Estado del runtime de una instancia, tal como lo ve el proveedor en este instante.</summary>
public sealed record StreamingHostInstanceStatus
{
    public required Guid SessionId { get; init; }
    public required StreamingHostRuntimeState State { get; init; }
    /// <summary>
    /// Solo true cuando el host acepta conexiones de clientes: el proceso responde como host
    /// (p. ej. su <c>serverinfo</c> contesta con la identidad de esta instancia). Que el proceso
    /// exista o que el puerto escuche no basta: un host puede estar arrancando o colgado.
    /// </summary>
    public bool AcceptingClients { get; init; }
    public ProcessIdentity? Process { get; init; }
    /// <summary>Por qué salió, si ya salió (ver <see cref="StreamingHostExitKind"/>).</summary>
    public StreamingHostExitKind ExitKind { get; init; }
    public DateTimeOffset? Since { get; init; }
    /// <summary>Motivo legible: última salida inesperada, dependencia ausente…</summary>
    public string? Detail { get; init; }
    public IReadOnlyList<StreamingHostEndpoint> Endpoints { get; init; } = [];
}

/// <summary>
/// Respuesta del sondeo de disponibilidad: lo que un cliente vería al conectarse.
/// </summary>
public sealed record StreamingHostReachability
{
    public required Guid SessionId { get; init; }
    /// <summary>El host contestó y la respuesta es de esta instancia.</summary>
    public required bool Reachable { get; init; }
    public DateTimeOffset CheckedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>Nombre que el host anuncia a los clientes.</summary>
    public string? HostName { get; init; }
    public string? HostVersion { get; init; }
    /// <summary>Hay un cliente transmitiendo ahora mismo.</summary>
    public bool Streaming { get; init; }
    /// <summary>Por qué no respondió, si no respondió.</summary>
    public string? Detail { get; init; }
}

public sealed record StreamingHostError(
    StreamingHostErrorCode Code,
    string Message,
    bool Retryable = false,
    IReadOnlyDictionary<string, string>? Data = null);

/// <summary>Resultado sin valor: éxito o error estructurado, nunca una excepción para lo esperable.</summary>
public sealed record StreamingHostResult(StreamingHostError? Error)
{
    public bool IsSuccess => Error is null;

    public static StreamingHostResult Ok() => new((StreamingHostError?)null);

    public static StreamingHostResult Fail(StreamingHostError error) => new(error);

    public static StreamingHostResult Fail(StreamingHostErrorCode code, string message, bool retryable = false) =>
        new(new StreamingHostError(code, message, retryable));
}

public sealed record StreamingHostResult<T>(T? Value, StreamingHostError? Error)
{
    public bool IsSuccess => Error is null;

    public static StreamingHostResult<T> Ok(T value) => new(value, null);

    public static StreamingHostResult<T> Fail(StreamingHostError error) => new(default, error);

    public static StreamingHostResult<T> Fail(StreamingHostErrorCode code, string message, bool retryable = false) =>
        new(default, new StreamingHostError(code, message, retryable));
}

/// <summary>
/// Configuración de una instancia. Los ajustes comunes los entiende el Core; lo específico del
/// host viaja en <see cref="Options"/> y el Core lo trata como opaco (lo persiste y lo devuelve).
/// </summary>
public sealed record StreamingHostConfiguration
{
    /// <summary>Nombre que publica el host a los clientes. Null = el nombre de la sesión.</summary>
    public string? PublishedName { get; init; }

    public StreamingHostProtocols Protocols { get; init; } = StreamingHostProtocols.Moonlight;

    public int BasePort { get; init; }
    public int WebRtcPort { get; init; }
    public int WebRtcMediaPortMin { get; init; }
    public int WebRtcMediaPortMax { get; init; }

    /// <summary>Opciones propias del proveedor: captura, encoder, salida, mando, VDD…</summary>
    public IReadOnlyDictionary<string, string?> Options { get; init; } = new Dictionary<string, string?>();
}

/// <summary>Credenciales del panel web del host. Las genera y las aplica el proveedor.</summary>
public sealed record StreamingHostCredentials(string Username, string PlainPassword);

/// <summary>
/// Todo lo que el proveedor necesita para arrancar una instancia. No contiene objetos del Core:
/// es serializable tal cual, para que el día que el proveedor corra fuera de proceso no cambie.
/// </summary>
public sealed record StreamingHostInstanceContext
{
    public required Guid SessionId { get; init; }

    /// <summary>Nombre de la sesión en OpenStreamMS (para logs y mensajes).</summary>
    public required string SessionName { get; init; }

    /// <summary>Sesión de Windows donde debe correr el host. 0 = la de consola.</summary>
    public uint WindowsSessionId { get; init; }

    /// <summary>Usuario de esa sesión: el host lanza ahí sus procesos y provisiona credenciales.</summary>
    public string? RunAsUser { get; init; }
    public string? RunAsDomain { get; init; }

    /// <summary>El host debe correr como SYSTEM dentro de la sesión (lo exige la captura del driver).</summary>
    public bool RunAsSystem { get; init; }

    public required string HostExecutablePath { get; init; }

    /// <summary>Carpeta privada de la instancia (binarios copiados, config, log).</summary>
    public required string InstanceDirectory { get; init; }

    /// <summary>Carpeta persistente donde el proveedor guarda el estado de emparejamiento.</summary>
    public required string StateDirectory { get; init; }

    public required StreamingHostPortRequest Ports { get; init; }

    public required StreamingHostConfiguration Configuration { get; init; }
}

public sealed record StreamingHostStopOptions
{
    /// <summary>Pide al host un cierre ordenado (volcado de estado) antes de matarlo.</summary>
    public bool Graceful { get; init; } = true;

    /// <summary>
    /// Presupuesto TOTAL de espera de la parada, incluido el tiempo que se espera el turno de la
    /// sesión (otro Start o Stop en curso). Al agotarse, si el turno ya está tomado se pasa a kill
    /// directo sin esperar más; si ni siquiera se obtuvo el turno, se devuelve
    /// <see cref="StreamingHostErrorCode.Timeout"/> y el host se deja como estaba. El volcado de
    /// estado y el kill posteriores son inmediatos y no esperan. Cero significa "no esperes": kill
    /// inmediato si el turno está libre. Se recorta a 30 s; un valor negativo cuenta como cero.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Evento estructurado del host. Sustituye la lectura del log de Sunshine para saber qué cliente
/// se conectó o qué mando virtual creó cada instancia.
/// </summary>
public sealed record StreamingHostEvent
{
    public required Guid SessionId { get; init; }
    public required StreamingHostEventKind Kind { get; init; }
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;

    public string? ClientName { get; init; }
    public string? ClientAddress { get; init; }
    /// <summary>Número de mando del host (el mismo que usa el cliente para elegir mando).</summary>
    public int? ControllerIndex { get; init; }
    public string? Protocol { get; init; }
    public string? Detail { get; init; }
    public IReadOnlyDictionary<string, string>? Data { get; init; }
}

/// <summary>Lo que el Core enseña en Diagnóstico sin saber nada del formato del host.</summary>
public sealed record StreamingHostDiagnostics
{
    public required string Summary { get; init; }
    public string? LogPath { get; init; }
    public string? Version { get; init; }
    public IReadOnlyList<string> Problems { get; init; } = [];
    public IReadOnlyDictionary<string, string> Properties { get; init; } = new Dictionary<string, string>();
}

/// <summary>Parámetros de plataforma que el Core entrega una vez al cargar el proveedor.</summary>
public sealed record StreamingHostInitializeContext
{
    public required string DataDirectory { get; init; }
    public required string CoreApiVersion { get; init; }
    public StreamingHostLogLevel LogLevel { get; init; } = StreamingHostLogLevel.Info;
}

public static class StreamingHostCompatibility
{
    /// <summary>
    /// Comprobación que hará el Component Manager antes de activar un componente.
    /// Devuelve el error o null si el proveedor habla un contrato que el Core entiende.
    /// </summary>
    public static StreamingHostError? Check(StreamingHostProviderInfo info, string coreApiVersion) =>
        info.CoreApi.IsCompatible(coreApiVersion)
            ? null
            : new StreamingHostError(
                StreamingHostErrorCode.Compatibility,
                $"El proveedor {info.ProviderId} {info.ProviderVersion} necesita Core API " +
                $"{info.CoreApi.MinVersion}..{info.CoreApi.MaxVersion ?? "∞"}; este Core es {coreApiVersion}.");
}
