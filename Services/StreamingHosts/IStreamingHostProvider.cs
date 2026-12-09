namespace OpenStreamMS.Services.StreamingHosts;

/// <summary>
/// Contrato del host de streaming (paso 2 de la discusión #71): lo único que el Core conoce de
/// Sunshine, Apollo o lo que venga. Todo es asíncrono, cancelable y con DTOs serializables, para que
/// el mismo contrato valga si el proveedor acaba corriendo fuera de proceso.
/// <para>
/// Reparto de responsabilidades, acordado en la discusión:
/// </para>
/// <list type="bullet">
/// <item>El proveedor es dueño de todo lo del host: su configuración, sus puertos para un puerto
/// base, sus credenciales y emparejamientos, su salud y sus eventos.</item>
/// <item>El Core conserva la asignación de puertos entre sesiones (es el único que las ve todas),
/// la sesión de Windows (usuario, RDP, pantalla, captura), el firewall y la UI.</item>
/// <item>El ciclo de vida del proveedor (install/update/uninstall) NO está aquí: pertenece al
/// Component Manager. Esta interfaz es el ciclo de vida del runtime del host.</item>
/// </list>
/// </summary>
public interface IStreamingHostProvider : IAsyncDisposable
{
    /// <summary>Identidad, versión y rango de Core API del proveedor.</summary>
    StreamingHostProviderInfo Info { get; }

    /// <summary>
    /// Eventos del host (clientes, mandos, caídas). Puede dispararse desde cualquier hilo; quien se
    /// suscribe se encarga de serializar. Los proveedores sin eventos estructurados no lo usan.
    /// </summary>
    event EventHandler<StreamingHostEvent>? EventRaised;

    /// <summary>Carga el proveedor y comprueba que su host está presente. Idempotente.</summary>
    Task<StreamingHostResult> InitializeAsync(StreamingHostInitializeContext context, CancellationToken cancellationToken = default);

    /// <summary>Qué sabe hacer. Se consulta antes de arrancar nada para decidir qué ofrece la UI.</summary>
    Task<StreamingHostResult<StreamingHostCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Puertos que ocupa una instancia con esos protocolos. Sin efectos secundarios: el Core lo usa
    /// para validar solapes y sugerir puertos libres antes de crear o arrancar la sesión.
    /// </summary>
    Task<StreamingHostResult<IReadOnlyList<StreamingHostPortClaim>>> PlanPortsAsync(StreamingHostPortRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Arranca el host de una instancia si no está ya en marcha (semántica de <c>EnsureRunning</c>):
    /// el monitor del Core lo llama cada pocos segundos y un host vivo no debe reiniciarse.
    /// </summary>
    Task<StreamingHostResult> StartAsync(StreamingHostInstanceContext instance, CancellationToken cancellationToken = default);

    /// <summary>
    /// Estado actual sin tocar nada más. Debe detectar que el proceso murió por su cuenta
    /// (<see cref="StreamingHostRuntimeState.Crashed"/>), no limitarse a recordar el último arranque:
    /// compara <see cref="ProcessIdentity"/> completo (PID reciclado = proceso distinto), y rellena
    /// <see cref="StreamingHostInstanceStatus.ExitKind"/> cuando el host sepa distinguir un cierre
    /// del usuario de una caída.
    /// </summary>
    Task<StreamingHostResult<StreamingHostInstanceStatus>> GetStatusAsync(Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// ¿Acepta esta instancia conexiones de clientes? Sondea al host como lo haría un cliente
    /// (protocolo de descubrimiento / <c>serverinfo</c>) y comprueba que la respuesta es de ESTA
    /// instancia. Para el monitor del Core y para la UI: "el proceso vive" no es "mi sesión sirve".
    /// </summary>
    Task<StreamingHostResult<StreamingHostReachability>> ProbeReadinessAsync(Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Para el host. Con <see cref="StreamingHostStopOptions.Graceful"/> debe pedirle que vuelque su
    /// estado (emparejamientos) antes de matarlo: hoy es <c>/api/restart</c> + espera + kill.
    /// </summary>
    Task<StreamingHostResult> StopAsync(Guid sessionId, StreamingHostStopOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Credenciales del panel para esa instancia; si <paramref name="rotate"/> es true, las renueva.
    /// El proveedor las aplica al host (p. ej. <c>--creds</c>) y el Core solo las guarda para la UI.
    /// </summary>
    Task<StreamingHostResult<StreamingHostCredentials>> EnsureCredentialsAsync(Guid sessionId, bool rotate, CancellationToken cancellationToken = default);

    /// <summary>
    /// Vuelca ya el estado de emparejamiento al backup persistente. El mirror periódico lo sigue
    /// haciendo el proveedor; esto cubre el momento justo tras un PIN o un emparejamiento.
    /// </summary>
    Task<StreamingHostResult> FlushStateAsync(Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>Versión del host, ruta del log y problemas detectados, para el paquete de diagnóstico.</summary>
    Task<StreamingHostResult<StreamingHostDiagnostics>> GetDiagnosticsAsync(Guid sessionId, CancellationToken cancellationToken = default);
}