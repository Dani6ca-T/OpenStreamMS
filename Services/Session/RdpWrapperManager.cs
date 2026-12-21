using System.Diagnostics;
using OpenStreamMS.Services;
using OpenStreamMS.Services.Localization;

namespace OpenStreamMS.Services.Session;

/// <summary>
/// Si el equipo admite varias sesiones de Windows a la vez. OpenStreamMS no instala ni configura
/// nada para conseguirlo: solo mira si el equipo ya lo permite.
/// </summary>
public record RdpWrapperStatus(
    /// <summary>true si el equipo admite varias sesiones a la vez (verde en el panel).</summary>
    bool    Allowed,
    /// <summary>
    /// Por qué: <c>"server"</c> (Windows Server con Host de sesión de Escritorio remoto),
    /// <c>"multiSessionEdition"</c> (Windows Enterprise multisesión), <c>"thirdParty"</c> (el
    /// servicio de Escritorio remoto usa otro componente instalado por el usuario),
    /// <c>"observed"</c> (ahora mismo hay varias sesiones activas) o null.
    /// </summary>
    string? Source,
    /// <summary>
    /// El componente del usuario está configurado pero el servicio de Escritorio remoto aún no lo
    /// ha cargado (se carga con la primera conexión o al reiniciar Windows).
    /// </summary>
    bool    Pending,
    /// <summary>true en Windows Server.</summary>
    bool    IsServer,
    /// <summary>Windows Server con el rol Host de sesión de Escritorio remoto. Null fuera de Server.</summary>
    bool?   SessionHostRole,
    /// <summary>Modo de licencias RDS: <c>"perUser"</c>, <c>"perDevice"</c>, <c>"notConfigured"</c> o null.</summary>
    string? LicensingMode,
    /// <summary>Sesiones de usuario activas ahora mismo.</summary>
    int     ActiveSessions,
    /// <summary>Edición de Windows (EditionID del registro).</summary>
    string? Edition,
    /// <summary>true si RDP-Tcp pasa por el proveedor de RemoteIdd (captura remoteidd disponible).</summary>
    bool    RemoteIdd,
    /// <summary>Versión de <c>termsrv.dll</c> del sistema (file version).</summary>
    string? TermsrvVersion,
    /// <summary>
    /// RemoteIdd instalado pero quitado de RDP-Tcp en el arranque porque no funcionaba:
    /// <c>"rdpTcpNotListening"</c>, <c>"notLoaded"</c> o <c>"singleSession"</c>. Null si no.
    /// </summary>
    string? RemoteIddOffReason,
    /// <summary>
    /// Lo mismo explicado para el usuario, en el idioma de la petición. También avisa, sin motivo,
    /// de que RemoteIdd se ha vuelto a poner solo y falta reiniciar el equipo.
    /// </summary>
    string? RemoteIddOffText);

/// <summary>
/// Multi-RDP: varias sesiones de Windows a la vez. Oficialmente es Windows Server con el rol Host
/// de sesión de Escritorio remoto y CAL de RDS. En Windows cliente (Home/Pro) depende de lo que
/// el usuario haya instalado por su cuenta y bajo su responsabilidad; OpenStreamMS no instala,
/// cambia ni quita nada de eso.
/// </summary>
public sealed class RdpWrapperManager
{
    private const string StockServiceDll = @"%SystemRoot%\System32\termsrv.dll";

    public RdpWrapperStatus GetStatus()
    {
        var isServer = IsServer();
        var edition  = ReadEdition();
        var rdsh     = isServer ? IsSessionHostInstalled() : (bool?)null;
        var thirdParty = !isServer && !IsStockServiceDll(ReadServiceDll());
        var loaded   = thirdParty ? IsServiceDllLoaded() : null;
        var active   = SafeCountActiveSessions();

        string? source =
            rdsh == true                                                             ? "server" :
            string.Equals(edition, "ServerRdsh", StringComparison.OrdinalIgnoreCase) ? "multiSessionEdition" :
            thirdParty                                                               ? "thirdParty" :
            active >= 2                                                              ? "observed" :
            null;
        // Componente del usuario configurado pero sin cargar: TermService parado (en Windows
        // cliente arranca con la primera conexión) o con la DLL anterior hasta reiniciar. Si ya
        // hay varias sesiones activas, funciona aunque no se haya podido mirar.
        var pending = source == "thirdParty" && loaded != true && active < 2;
        var offReason = RemoteIddOffReason();

        return new RdpWrapperStatus(
            Allowed:         source is not null && !pending,
            Source:          source,
            Pending:         pending,
            IsServer:        isServer,
            SessionHostRole: rdsh,
            LicensingMode:   isServer ? ReadLicensingMode() : null,
            ActiveSessions:  active,
            Edition:         edition,
            RemoteIdd:       IsRemoteIddActive(),
            TermsrvVersion:  ReadTermsrvVersion(),
            RemoteIddOffReason: offReason,
            RemoteIddOffText:   offReason is not null ? RemoteIddOffText(offReason) :
                                IsRemoteIddRetryWaitingForRestart() ? RequestCulture.T("rdpwrap.remoteIddRestart") : null);
    }

    // ── Arranque: RemoteIdd ──────────────────────────────────────────────────

    /// <summary>Proveedor de protocolo de RemoteIdd (Native/RemoteIdd/Provider/install.ps1).</summary>
    public const string RemoteIddProviderClsid = "{8B0F3C51-2D7A-4F6E-A1C9-5E4D2B7F0A36}";
    private const string RdpTcpKey     = @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp";
    private const string RdpCoreTsClsid = "{5828227c-20cf-4408-b73f-73ab70b8849f}";

    /// <summary>true si RDP-Tcp pasa por el proveedor de RemoteIdd.</summary>
    public static bool IsRemoteIddActive()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RdpTcpKey);
            return string.Equals(key?.GetValue("LoadableProtocol_Object") as string, RemoteIddProviderClsid,
                                 StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// Al arrancar, antes de levantar puestos: deja en el log si el equipo admite varias sesiones
    /// y, si RemoteIdd está puesto en RDP-Tcp pero RDP-Tcp no escucha (Windows cliente sin nada
    /// que admita su proveedor, o un Windows Update que lo rompió), quita RemoteIdd de RDP-Tcp
    /// para no dejar el equipo sin Escritorio remoto. Los puestos con captura remoteidd arrancan
    /// entonces con la captura de siempre. Para volver a RemoteIdd: install.ps1.
    /// </summary>
    public void EnsureMultiRdp(CancellationToken ct)
    {
        try { EnsureMultiRdpCore(ct); }
        finally { MultiRdpCheckedSource.TrySetResult(); }
        WatchForMultiRdp(ct);
    }

    private static readonly TaskCompletionSource MultiRdpCheckedSource =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Se completa cuando <see cref="EnsureMultiRdp"/> ha terminado. Los puestos esperan a esto
    /// antes de autoarrancar: si no, arrancan con captura remoteidd y un instante después se quita
    /// RemoteIdd, y Sunshine se queda sin pantalla.
    /// </summary>
    public static Task MultiRdpChecked => MultiRdpCheckedSource.Task;

    /// <summary>
    /// RemoteIdd instalado después de que arrancara TermService: install.ps1 no reinicia TermService
    /// (se quedaba colgado al pararse), así que el proveedor entra al reiniciar el equipo. Mientras
    /// tanto no está roto, está pendiente: ni se usa ni se deshace.
    /// Lo que cuenta es si TermService tiene el proveedor cargado, no la fecha de la instalación:
    /// al actualizar OpenStreamMS se reinstala RemoteIdd con TermService en marcha, y el proveedor
    /// anterior sigue cargado y dando RemoteIdd a las conexiones locales. Si se tomara por
    /// pendiente, Sunshine arrancaría con la captura de siempre sobre una pantalla RemoteIdd y
    /// Moonlight no llegaría a ver imagen.
    /// </summary>
    public static bool IsRemoteIddPendingRestart()
    {
        try
        {
            if (!IsRemoteIddActive()) return false;
            if (IsRemoteIddProviderLoaded() == true) return false;

            // Sin el proveedor cargado (o sin poder mirarlo) se decide por la fecha de la instalación:
            // en el arranque del PC TermService puede no haberlo cargado aún y no está pendiente.
            var state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                                     "OpenStreamMS", "remoteidd-install.json");
            if (!File.Exists(state)) return false;
            var pid = GetServicePid("TermService");
            if (pid == 0) return false;
            using var p = Process.GetProcessById((int)pid);
            return File.GetLastWriteTime(state) > p.StartTime;
        }
        catch { return false; }
    }

    /// <summary>
    /// true si el proceso de TermService tiene cargado OsmsRdsProvider.dll (de cualquier
    /// instalación: install.ps1 renombra el que está en uso a .old-*); null si TermService no está
    /// en marcha o no se pudo comprobar.
    /// </summary>
    private static bool? IsRemoteIddProviderLoaded()
    {
        try
        {
            var pid = GetServicePid("TermService");
            if (pid == 0) return null;
            using var p = Process.GetProcessById((int)pid);
            foreach (ProcessModule m in p.Modules)
                if (Path.GetFileName(m.FileName).StartsWith("OsmsRdsProvider.dll", StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
        catch { return null; }
    }

    /// <summary>RemoteIdd puesto en RDP-Tcp y ya cargado (no pendiente de reiniciar el equipo).</summary>
    public static bool IsRemoteIddUsable() => IsRemoteIddActive() && !IsRemoteIddPendingRestart();

    private void EnsureMultiRdpCore(CancellationToken ct)
    {
        var st = GetStatus();
        if (st.Allowed)
            Logger.Log($"[MultiRdp] Varias sesiones a la vez: sí ({st.Source}). Estado: {st}");
        else if (st.Pending)
            Logger.Warning($"[MultiRdp] Varias sesiones a la vez: pendiente de que se cargue el servicio de Escritorio remoto. Estado: {st}");
        else
            Logger.Warning($"[MultiRdp] Este equipo no admite varias sesiones a la vez: solo funciona una sesión RDP. Estado: {st}");

        if (!IsRemoteIddActive()) return;
        if (IsRemoteIddPendingRestart())
        {
            Logger.Error("[MultiRdp] RemoteIdd instalado y pendiente de reiniciar el equipo: hasta entonces los " +
                         "puestos usan la captura de siempre.");
            return;
        }
        // Si Windows no puede montar la pantalla del puesto, cada sesión se corta al minuto: no
        // hay que esperar al listener para saberlo.
        string? problem = RemoteIddDeviceProblem();
        if (problem is null)
        {
            // En el arranque del PC TermService puede tardar en abrir el listener.
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while ((problem = RemoteIddProblem()) is not null && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
                Thread.Sleep(2000);
        }
        if (problem is null)
        {
            ClearRemoteIddOff();
            Logger.Log("[MultiRdp] RDP-Tcp escuchando con el proveedor de RemoteIdd: RemoteIdd disponible.");
            WatchRemoteIddDevice();
            return;
        }
        // Se quita para no dejar el equipo sin Escritorio remoto. No se marca como imposible: la
        // próxima actualización o reinstalación de OpenStreamMS lo vuelve a poner y a probar (el
        // usuario puede haber cambiado entre tanto lo que permite varias sesiones).
        Logger.Error("[MultiRdp] " + RemoteIddOffText(problem));
        LeaveRemoteIdd();
        SaveRemoteIddOff(problem);
        ApplyTermServiceChange();
        Logger.Log($"[MultiRdp] RemoteIdd fuera de RDP-Tcp. Estado: {GetStatus()}");
    }

    /// <summary>Null si el equipo admite varias sesiones y RDP-Tcp escucha; si no, el código del motivo.</summary>
    private string? RemoteIddProblem()
    {
        var st = GetStatus();
        if (st.Pending)           return "notLoaded";
        if (!st.Allowed)          return "singleSession";
        if (!IsRdpTcpListening()) return "rdpTcpNotListening";
        return null;
    }

    // ── Pantalla del puesto que Windows no puede montar ──────────────────────

    /// <summary>Id de instancia de las pantallas de RemoteIdd (SWD\RemoteDisplayEnum\OsmsRemoteIdd_…).</summary>
    private const string RemoteIddDeviceTag = "OsmsRemoteIdd";
    private const string PnpConfigChannel   = "Microsoft-Windows-Kernel-PnP/Configuration";
    /// <summary>Kernel-PnP: "no se pudo configurar el dispositivo".</summary>
    private const int DeviceConfigFailedEvent = 401;

    /// <summary>
    /// Null si nada indica que Windows no pueda montar la pantalla de RemoteIdd; si no, el motivo.
    /// Con RemoteIdd activo pero sin su pantalla, rdpcorets corta cada sesión al minuto
    /// (ERRINFO_CLOSE_STACK_ON_DRIVER_NOT_READY): visto en Windows 10 (issue #80 y un correo)
    /// cuando el INF incluía WUDFRD.inf, que solo trae Windows 11. Con el reflector declarado en
    /// el propio INF no debería pasar; esto queda de red por si otro motivo deja el dispositivo
    /// sin configurar. Que falte wudfrd.inf no dice nada: en Windows 10 no existe.
    /// </summary>
    internal static string? RemoteIddDeviceProblem() =>
        RemoteIddDeviceFailedSince(RemoteIddInstalledAt()) ? "deviceFailed" : null;

    /// <summary>Hora de la última instalación de RemoteIdd: los fallos anteriores no cuentan.</summary>
    private static DateTime RemoteIddInstalledAt()
    {
        var state = ProgramDataFile("remoteidd-install.json");
        return File.Exists(state) ? File.GetLastWriteTimeUtc(state) : DateTime.MinValue;
    }

    /// <summary>true si el registro de Kernel-PnP tiene un 401 de una pantalla de RemoteIdd desde <paramref name="sinceUtc"/>.</summary>
    private static bool RemoteIddDeviceFailedSince(DateTime sinceUtc)
    {
        try
        {
            var query = new System.Diagnostics.Eventing.Reader.EventLogQuery(PnpConfigChannel,
                System.Diagnostics.Eventing.Reader.PathType.LogName,
                $"*[System[EventID={DeviceConfigFailedEvent}]]") { ReverseDirection = true };
            using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(query);
            for (var rec = reader.ReadEvent(); rec is not null; rec = reader.ReadEvent())
            {
                using (rec)
                {
                    if (rec.TimeCreated is { } t && t.ToUniversalTime() < sinceUtc) return false;   // del más reciente al más antiguo
                    if (IsRemoteIddDeviceEvent(rec)) return true;
                }
            }
        }
        catch (Exception ex) { Logger.Warning($"[MultiRdp] No se pudo leer {PnpConfigChannel}: {ex.Message}"); }
        return false;
    }

    private static bool IsRemoteIddDeviceEvent(System.Diagnostics.Eventing.Reader.EventRecord rec)
    {
        // ToXml lleva los datos del evento (DeviceInstanceId, DriverName…) sin depender del idioma.
        try { return rec.ToXml().Contains(RemoteIddDeviceTag, StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private static System.Diagnostics.Eventing.Reader.EventLogWatcher? _deviceWatcher;
    private static int _deviceFailureHandled;

    /// <summary>
    /// Con RemoteIdd en uso, vigila los 401 de Kernel-PnP: el primero de una pantalla de RemoteIdd
    /// lo quita de RDP-Tcp como al arrancar. Sin esto, el puesto que lo sufre se queda sin
    /// imagen y se corta al minuto hasta que se reinicie el equipo.
    /// </summary>
    private static void WatchRemoteIddDevice()
    {
        if (_deviceWatcher is not null) return;
        try
        {
            var query = new System.Diagnostics.Eventing.Reader.EventLogQuery(PnpConfigChannel,
                System.Diagnostics.Eventing.Reader.PathType.LogName,
                $"*[System[EventID={DeviceConfigFailedEvent}]]");
            var watcher = new System.Diagnostics.Eventing.Reader.EventLogWatcher(query);
            watcher.EventRecordWritten += (_, e) =>
            {
                using var rec = e.EventRecord;
                if (rec is null || !IsRemoteIddDeviceEvent(rec)) return;
                if (Interlocked.Exchange(ref _deviceFailureHandled, 1) == 1) return;
                try { TurnOffAfterDeviceFailure(); }
                catch (Exception ex) { Logger.Error($"[MultiRdp] No se pudo quitar RemoteIdd tras el fallo de su pantalla: {ex.Message}"); }
            };
            watcher.Enabled = true;
            _deviceWatcher = watcher;
        }
        catch (Exception ex) { Logger.Warning($"[MultiRdp] No se puede vigilar {PnpConfigChannel}: {ex.Message}"); }
    }

    private static void TurnOffAfterDeviceFailure()
    {
        if (!IsRemoteIddActive()) return;
        const string problem = "deviceFailed";
        Logger.Error("[MultiRdp] " + RemoteIddOffText(problem));
        LeaveRemoteIdd();
        SaveRemoteIddOff(problem);
        // Con sesiones abiertas TermService no se reinicia: el cambio entra al reiniciar el equipo.
        ApplyTermServiceChange();
    }

    // ── RemoteIdd de vuelta cuando el equipo ya admite varias sesiones ───────

    private static System.Threading.Timer? _multiRdpWatcher;
    private static int _checkingMultiRdp;

    /// <summary>
    /// En una instalación limpia OpenStreamMS arranca antes de que haya nada que permita varias
    /// sesiones: quita RemoteIdd, y si luego se instala (una extensión, o a mano) nadie lo volvía a
    /// poner hasta actualizar OpenStreamMS. Se mira cada minuto en vez de al instalar la extensión
    /// porque el cambio puede llegar más tarde (RDPAutoPatch lo pospone con sesiones abiertas) o
    /// por fuera del panel. Sin remoteidd-off.json solo cuesta mirar si existe el fichero.
    /// </summary>
    private void WatchForMultiRdp(CancellationToken ct)
    {
        if (_multiRdpWatcher is not null || ct.IsCancellationRequested) return;
        var every = TimeSpan.FromMinutes(1);
        _multiRdpWatcher = new System.Threading.Timer(_ =>
        {
            if (ct.IsCancellationRequested || Interlocked.Exchange(ref _checkingMultiRdp, 1) == 1) return;
            try { RetryRemoteIdd(); }
            catch (Exception ex) { Logger.Warning($"[MultiRdp] No se pudo volver a poner RemoteIdd: {ex.Message}"); }
            finally { Volatile.Write(ref _checkingMultiRdp, 0); }
        }, null, every, every);
    }

    /// <summary>
    /// Vuelve a poner RemoteIdd en RDP-Tcp si se quitó porque el equipo solo admitía una sesión y
    /// ya admite varias. No reinicia TermService: cortaría sesiones, y RDPAutoPatch toma un
    /// reinicio durante su comprobación por un fallo de TermWrap y lo desactiva. Entra en vigor al
    /// reiniciar el equipo, y ese arranque lo comprueba como siempre.
    /// </summary>
    private void RetryRemoteIdd()
    {
        if (!File.Exists(RemoteIddOffFile) || RemoteIddOffReason() is not { } reason) return;
        var st = GetStatus();
        var setup = MultiRdpSetup(st.Source, ReadServiceDll(), st.TermsrvVersion);
        if (!ShouldRetryRemoteIdd(reason, st.Allowed, st.Source, setup, ReadRemoteIddRetry(RemoteIddOffFile))) return;

        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RdpTcpKey, writable: true);
        var inner = key?.GetValue("OsmsInnerProtocol_Object") as string;
        var current = key?.GetValue("LoadableProtocol_Object") as string;
        // Si otro programa (DuoStream) ha puesto el suyo mientras tanto, no se toca.
        if (key is null || string.IsNullOrWhiteSpace(current) ||
            !string.Equals(current, string.IsNullOrWhiteSpace(inner) ? RdpCoreTsClsid : inner, StringComparison.OrdinalIgnoreCase))
            return;
        if (!IsRemoteIddProviderRegistered()) return;

        // Primero el intento: si algo falla después, no se repite cada minuto. La fecha de la
        // instalación marca RemoteIdd como pendiente de reiniciar (IsRemoteIddPendingRestart): sin
        // eso Sunshine buscaría ya una pantalla que TermService aún no da.
        WriteRemoteIddOff(RemoteIddOffFile, reason, setup);
        File.SetLastWriteTimeUtc(ProgramDataFile("remoteidd-install.json"), DateTime.UtcNow);
        key.SetValue("LoadableProtocol_Object", RemoteIddProviderClsid, Microsoft.Win32.RegistryValueKind.String);
        Logger.Warning($"[MultiRdp] El equipo ya admite varias sesiones ({st.Source}): RemoteIdd vuelve a RDP-Tcp. " +
                       "Se usará al reiniciar el equipo.");
    }

    /// <summary>
    /// Solo si se quitó por no haber varias sesiones (no por un fallo de RemoteIdd), si ahora las
    /// hay por algo ya cargado, y una vez por cada combinación de componente y termsrv.dll.
    /// "observed" no vale: con el termsrv.dll de serie no se carga el proveedor aunque se vean
    /// varias sesiones.
    /// </summary>
    internal static bool ShouldRetryRemoteIdd(string offReason, bool allowed, string? source, string setup, string? retriedWith) =>
        offReason is "singleSession" or "notLoaded" &&
        allowed && source is "server" or "multiSessionEdition" or "thirdParty" &&
        !string.Equals(setup, retriedWith, StringComparison.OrdinalIgnoreCase);

    /// <summary>Lo que permite varias sesiones ahora: si cambia, merece la pena otro intento.</summary>
    internal static string MultiRdpSetup(string? source, string? serviceDll, string? termsrvVersion) =>
        $"{source}|{serviceDll}|{termsrvVersion}";

    /// <summary>true si la clase COM del proveedor está registrada y su DLL existe.</summary>
    private static bool IsRemoteIddProviderRegistered()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            $@"SOFTWARE\Classes\CLSID\{RemoteIddProviderClsid}\InprocServer32");
        return key?.GetValue(null) is string dll && File.Exists(Environment.ExpandEnvironmentVariables(dll.Trim('"')));
    }

    /// <summary>RemoteIdd se ha vuelto a poner solo y falta reiniciar el equipo para usarlo.</summary>
    private static bool IsRemoteIddRetryWaitingForRestart() =>
        ReadRemoteIddRetry(RemoteIddOffFile) is not null && IsRemoteIddPendingRestart();

    // ── RemoteIdd quitado: motivo para el panel y el diagnóstico ─────────────

    private static string ProgramDataFile(string name) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenStreamMS", name);

    /// <summary>
    /// Lo deja el arranque al quitar RemoteIdd de RDP-Tcp. Sin él, después del reinicio el panel
    /// vería RemoteIdd sin más, como si nunca se hubiera instalado.
    /// </summary>
    private static string RemoteIddOffFile => ProgramDataFile("remoteidd-off.json");

    /// <summary>
    /// Texto para el usuario y el log: qué pasa, por qué y cuándo se vuelve a probar. En una
    /// petición del panel, en su idioma; en el arranque, en el de Windows.
    /// </summary>
    public static string RemoteIddOffText(string reason)
    {
        var text = RequestCulture.T("rdpwrap.remoteIddOff", RequestCulture.T("rdpwrap." + reason));
        if (reason is "singleSession" or "notLoaded") text += " " + RequestCulture.T("rdpwrap.remoteIddAuto");
        // Sunshine corre entonces como el usuario, y Windows no le deja enviar ratón y teclado a
        // ventanas elevadas (issue #101).
        return text + " " + RequestCulture.T("rdpwrap.remoteIddElevated");
    }

    /// <summary>
    /// Motivo por el que se quitó RemoteIdd, si sigue instalado y fuera de RDP-Tcp; null si está
    /// puesto (se está probando otra vez o funciona), desinstalado o nunca se quitó.
    /// </summary>
    public static string? RemoteIddOffReason() =>
        ReadRemoteIddOff(RemoteIddOffFile, ProgramDataFile("remoteidd-install.json"), IsRemoteIddActive());

    internal static string? ReadRemoteIddOff(string offFile, string installState, bool remoteIddActive)
    {
        if (remoteIddActive || !File.Exists(installState)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(offFile));
            return doc.RootElement.TryGetProperty("reason", out var r) && r.GetString() is { Length: > 0 } reason
                ? reason : null;
        }
        catch { return null; }
    }

    /// <summary>Con qué componente se volvió a poner RemoteIdd la última vez; null si no se ha intentado.</summary>
    internal static string? ReadRemoteIddRetry(string offFile)
    {
        if (!File.Exists(offFile)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(offFile));
            return doc.RootElement.TryGetProperty("retriedWith", out var r) ? r.GetString() : null;
        }
        catch { return null; }
    }

    internal static void WriteRemoteIddOff(string offFile, string reason, string? retriedWith = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(offFile)!);
        File.WriteAllText(offFile, System.Text.Json.JsonSerializer.Serialize(
            new { reason, when = DateTimeOffset.Now.ToString("o"), retriedWith }));
    }

    private static void SaveRemoteIddOff(string reason)
    {
        try { WriteRemoteIddOff(RemoteIddOffFile, reason, ReadRemoteIddRetry(RemoteIddOffFile)); }
        catch (Exception ex) { Logger.Warning($"[MultiRdp] No se pudo guardar el motivo de quitar RemoteIdd: {ex.Message}"); }
    }

    private static void ClearRemoteIddOff()
    {
        try { File.Delete(RemoteIddOffFile); } catch { }
    }

    private static bool IsRdpTcpListening()
    {
        int port = 3389;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RdpTcpKey);
            if (key?.GetValue("PortNumber") is int p && p > 0) port = p;
        }
        catch { }
        return System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpListeners().Any(e => e.Port == port);
    }

    /// <summary>
    /// Quita el proveedor de RemoteIdd de RDP-Tcp. El driver y la DLL del proveedor se quedan
    /// instalados; uninstall.ps1 los quita.
    /// </summary>
    private static void LeaveRemoteIdd()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RdpTcpKey, writable: true);
        if (key is null) return;
        var inner = key.GetValue("OsmsInnerProtocol_Object") as string;
        if (string.IsNullOrWhiteSpace(inner)) inner = RdpCoreTsClsid;
        key.SetValue("LoadableProtocol_Object", inner, Microsoft.Win32.RegistryValueKind.String);
        Logger.Log($"[MultiRdp] RDP-Tcp devuelto a {inner} (RemoteIdd fuera).");
    }

    /// <summary>
    /// Reinicia TermService para que cargue el cambio, salvo con sesiones remotas o de puesto
    /// abiertas: pararlo así puede dejarlo a medias (StopPending) y colgar el apagado. Entonces el
    /// cambio queda en el registro y se aplica en el próximo arranque del equipo.
    /// </summary>
    private static void ApplyTermServiceChange()
    {
        var live = OpenStreamMS.Core.Helpers.RdpSessionCreator.DescribeNonConsoleUserSessions();
        if (live.Count > 0)
        {
            Logger.Log("[MultiRdp] " + BackendText.Get("rdpwrap.openSessionsPreventRestart", string.Join(", ", live)));
            return;
        }
        using var sc = new System.ServiceProcess.ServiceController("TermService");
        if (sc.Status != System.ServiceProcess.ServiceControllerStatus.Stopped)
        {
            sc.Stop(); // ServiceController para antes los dependientes (UmRdpService).
            sc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
        }
        sc.Start();
        sc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
        Logger.Log("[MultiRdp] " + BackendText.Get("rdpwrap.termServiceRestarted"));
    }

    // ── Detección ────────────────────────────────────────────────────────────

    /// <summary>ProductType del registro: WinNT es Windows cliente; ServerNT y LanmanNT, Server.</summary>
    private static bool IsServer()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\ProductOptions");
            var type = key?.GetValue("ProductType") as string;
            return type is not null && !type.Equals("WinNT", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string? ReadEdition()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return key?.GetValue("EditionID") as string;
        }
        catch { return null; }
    }

    /// <summary>
    /// Rol Host de sesión de Escritorio remoto: con él, TSAppCompat = 1. Sin el rol, Windows Server
    /// solo admite dos sesiones de administración.
    /// </summary>
    private static bool IsSessionHostInstalled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server");
            return key?.GetValue("TSAppCompat") is int v && v == 1;
        }
        catch { return false; }
    }

    /// <summary>Modo de licencias RDS: primero la directiva de grupo, luego la configuración local.</summary>
    private static string? ReadLicensingMode()
    {
        int? mode = null;
        try
        {
            using (var gpo = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services"))
                if (gpo?.GetValue("LicensingMode") is int g) mode = g;
            if (mode is null)
                using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\RCM\Licensing Core"))
                    if (key?.GetValue("LicensingMode") is int l) mode = l;
        }
        catch { }
        return mode switch { 2 => "perDevice", 4 => "perUser", null => null, _ => "notConfigured" };
    }

    private static string? ReadServiceDll()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine
                .OpenSubKey(@"SYSTEM\CurrentControlSet\Services\TermService\Parameters");
            return key?.GetValue("ServiceDll", null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
        catch { return null; }
    }

    private static bool IsStockServiceDll(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var full  = Environment.ExpandEnvironmentVariables(value);
        var stock = Environment.ExpandEnvironmentVariables(StockServiceDll);
        return string.Equals(Path.GetFullPath(full), Path.GetFullPath(stock), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Mira si la DLL de ServiceDll está en los módulos del svchost de TermService: que el
    /// registro apunte a ella no basta, hasta reiniciar el servicio sigue cargada la anterior.
    /// Null si TermService está parado o no se puede leer el proceso.
    /// </summary>
    private static bool? IsServiceDllLoaded()
    {
        try
        {
            var value = ReadServiceDll();
            if (value is null) return null;
            var dll = Path.GetFullPath(Environment.ExpandEnvironmentVariables(value));
            var pid = GetServicePid("TermService");
            if (pid == 0) return null;
            using var p = Process.GetProcessById((int)pid);
            foreach (ProcessModule m in p.Modules)
                if (string.Equals(m.FileName, dll, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
        catch { return null; }
    }

    private static int SafeCountActiveSessions()
    {
        try { return OpenStreamMS.Core.Helpers.RdpSessionCreator.CountActiveUserSessions(); }
        catch { return 0; }
    }

    private static uint GetServicePid(string name)
    {
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return 0;
        try
        {
            var svc = OpenServiceW(scm, name, SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return 0;
            try
            {
                var buf = new byte[36]; // SERVICE_STATUS_PROCESS
                if (!QueryServiceStatusEx(svc, 0 /* SC_STATUS_PROCESS_INFO */, buf, buf.Length, out _)) return 0;
                const uint SERVICE_RUNNING = 4;
                return BitConverter.ToUInt32(buf, 4) == SERVICE_RUNNING ? BitConverter.ToUInt32(buf, 28) : 0;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private const uint SC_MANAGER_CONNECT   = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;

    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);
    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);
    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr svc, int infoLevel, byte[] buffer, int size, out int needed);
    [System.Runtime.InteropServices.DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr h);

    private static string? ReadTermsrvVersion()
    {
        try
        {
            var path = Path.Combine(Environment.SystemDirectory, "termsrv.dll");
            if (!File.Exists(path)) return null;
            return FileVersionInfo.GetVersionInfo(path).FileVersion;
        }
        catch { return null; }
    }
}
