using OpenStreamMS.Core.Helpers;
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http.Headers;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;

namespace OpenStreamMS.Services.Sunshine
{
    public enum SunshineRunStatus
    {
        Running,
        Started,
        UnexpectedExit,
        /// <summary>El usuario lo cerró desde el panel de Sunshine: no hay que relanzarlo.</summary>
        StoppedByUser,
        /// <summary>Reinicio pedido desde el panel: Sunshine espera que su supervisor lo relance.</summary>
        RestartRequested,
        LaunchFailed
    }

    public sealed record SunshineRunResult(
        SunshineRunStatus Status,
        int Pid = 0,
        string? Message = null,
        int? ExitCode = null);

    public class SunshineManager
    {
        private readonly string _sunshineExe;
        private readonly bool   _vddEnabled;
        private readonly SunshineConfigurator.SunshineConfig _cfg;
        private SunshineConfigurator.SunshineCredentials? _creds;
        /// <summary>
        /// Credenciales con las que corre el proceso VIVO. Tras rotarlas, el panel sigue aceptando
        /// las anteriores hasta el proximo arranque, y el cierre limpio tiene que autenticarse con
        /// las que el proceso conoce (si no, /api/restart da 401 y se pierde el flush).
        /// </summary>
        private SunshineConfigurator.SunshineCredentials? _liveCreds;
        private readonly Dictionary<string, string>? _envOverrides;
        /// <summary>
        /// Sunshine como SYSTEM dentro de la sesión del puesto (como hace sunshinesvc en la
        /// consola). Lo exige capture = remoteidd: el driver publica en Global\ con DACL de
        /// SYSTEM/LocalService/administradores y Sunshine duplica la textura desde el WUDFHost.
        /// Sunshine lanza las apps con el usuario de su propia sesión (misc.cpp de sunshine-webrtc).
        /// </summary>
        private readonly bool _runAsSystem;
        private readonly string? _statePersistPath;
        private readonly string? _stateAliasPath;
        private FileSystemWatcher? _stateWatcher;
        private System.Threading.Timer? _statePollTimer;
        private DateTime _lastMirrorUtc = DateTime.MinValue;
        private readonly object _mirrorLock = new();
        private int  _sunshinePid = 0;
        /// <summary>
        /// Handle del proceso lanzado. Sin él no se puede leer el código de salida después de que
        /// muera, y con él se distingue un cierre pedido desde el panel de Sunshine de una caída.
        /// </summary>
        private Process? _trackedProcess;
        /// <summary>Último código de salida conocido del host (null si no se pudo leer).</summary>
        public int? LastExitCode { get; private set; }
        /// <summary>
        /// Dice si la sesión de Windows del puesto sigue viva con su usuario iniciado. Se inyecta
        /// en pruebas; en producción consulta WTS.
        /// </summary>
        private readonly Func<uint, bool> _sessionSignedIn;
        /// <summary>
        /// PID de una salida 0 observada con la sesión aún iniciada. El siguiente EnsureRunning
        /// vuelve a consultar WTS antes de relanzar; se limpia al arrancar o parar.
        /// </summary>
        private int? _cleanExitRecheckPid;
        private bool _configured  = false;
        private DateTime _lastStartLocal = DateTime.MinValue;

        public SunshineManager(string sunshineExePath,
                               bool vddEnabled,
                               SunshineConfigurator.SunshineConfig cfg,
                               SunshineConfigurator.SunshineCredentials? credentials = null,
                               Dictionary<string, string>? envOverrides = null,
                               string? statePersistPath = null,
                               string? stateAliasPath = null,
                               bool runAsSystem = false,
                               Func<string, bool>? uniqueIdTaken = null,
                               Func<uint, bool>? sessionSignedIn = null)
        {
            _runAsSystem           = runAsSystem;
            _uniqueIdTaken         = uniqueIdTaken;
            _sessionSignedIn       = sessionSignedIn ?? WindowsSessionProbe.IsUserSignedIn;
            _sunshineExe           = sunshineExePath;
            _vddEnabled            = vddEnabled;
            _cfg                   = cfg;
            _creds                 = credentials;
            _liveCreds             = credentials;
            _envOverrides          = envOverrides;
            _statePersistPath      = statePersistPath;
            _stateAliasPath        = stateAliasPath;
        }

        /// <summary>
        /// Dice si otra sesión ya usa ese <c>uniqueid</c> de Sunshine. Moonlight identifica el
        /// equipo por él: dos instancias con el mismo se confunden en un solo host.
        /// </summary>
        private readonly Func<string, bool>? _uniqueIdTaken;

        private string ActiveStatePath =>
            Path.Combine(Path.GetDirectoryName(_sunshineExe)!, "config", "sunshine_state.json");

        /// <summary>TVs Moonlight WebRTC emparejados (Sunshine con WebRTC los guarda junto a su conf).</summary>
        private string ActiveTvClientsPath =>
            Path.Combine(Path.GetDirectoryName(_sunshineExe)!, "config", TvClientsFileName);

        private const string TvClientsFileName = "webrtc_tv_clients.json";

        /// <summary>
        /// Lanza sunshine.exe en la sesión RDP indicada si no está ya corriendo.
        /// Si VDD está habilitado, parchea apps.json antes del primer arranque.
        /// </summary>
        public SunshineRunResult EnsureRunning(uint sessionId)
        {
            // Camino caliente: el monitor pasa por aqui cada 5 s por sesion. Sin log:
            // antes escribia una linea por tick (~17k/dia) en disco y en el log de sesion.
            if (_sunshinePid > 0 && IsProcessAlive(_sunshinePid))
                return new SunshineRunResult(SunshineRunStatus.Running, _sunshinePid);

            if (_sunshinePid == 0 && _cleanExitRecheckPid is { } recheckPid)
            {
                _cleanExitRecheckPid = null;
                bool stillSignedIn = false;
                try { stillSignedIn = _sessionSignedIn(sessionId); }
                catch { stillSignedIn = false; }
                if (!stillSignedIn)
                    return UnexpectedExit(recheckPid, CleanExitCode);
            }

            if (_sunshinePid > 0)
            {
                var deadPid = _sunshinePid;
                _sunshinePid = 0;

                var exitCode = ReadExitCodeAndDetach();
                LastExitCode = exitCode;
                var uptime = _lastStartLocal == DateTime.MinValue ? TimeSpan.Zero : DateTime.Now - _lastStartLocal;

                // El panel de Sunshine cierra con ERROR_SHUTDOWN_IN_PROGRESS (1115) y reinicia con
                // salida 0. Sin esto, cualquier salida se trataba como caída y el monitor relanzaba
                // Sunshine que el usuario acababa de cerrar. Pero Windows también mata Sunshine
                // con salida 0 al cerrar la sesión (WM_ENDSESSION): solo es un reinicio del host
                // si la sesión del puesto sigue viva con su usuario; si no, se recupera la sesión.
                bool sessionSignedIn = false;
                if (exitCode == CleanExitCode && uptime > StartupWindow)
                {
                    try { sessionSignedIn = _sessionSignedIn(sessionId); }
                    catch { sessionSignedIn = false; }
                    if (sessionSignedIn)
                        _cleanExitRecheckPid = deadPid;
                }
                switch (ClassifyExit(exitCode, uptime, sessionSignedIn))
                {
                    case SunshineRunStatus.StoppedByUser:
                    {
                        const string quit = "Sunshine se cerró desde su panel (exit 1115); no se relanza.";
                        Logger.Log($"[Sunshine] {quit} PID={deadPid}.");
                        return new SunshineRunResult(SunshineRunStatus.StoppedByUser, 0, quit, exitCode);
                    }
                    case SunshineRunStatus.RestartRequested:
                    {
                        const string restart = "Sunshine pidió reiniciarse desde su panel (exit 0).";
                        Logger.Log($"[Sunshine] {restart} PID={deadPid}.");
                        return new SunshineRunResult(SunshineRunStatus.RestartRequested, 0, restart, exitCode);
                    }
                }

                return UnexpectedExit(deadPid, exitCode);
            }

            if (!File.Exists(_sunshineExe))
            {
                var message = $"sunshine.exe not found at: {_sunshineExe}";
                Logger.Error($"[Sunshine] {message}");
                return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, message);
            }

            if (!_configured)
            {
                // Restaurar estado (incluye named_devices = dispositivos emparejados) ANTES
                // de tocar credenciales, así --creds opera sobre el JSON con los pareos
                // intactos y solo reescribe username/salt/password.
                RestoreStateBackup();
                RestoreTvClientsBackup();

                try
                {
                    SunshineConfigurator.WriteConfig(_sunshineExe, _cfg);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Sunshine] No se pudo actualizar sunshine.conf: {ex.Message}");
                }

                if (_creds is not null)
                {
                    try
                    {
                        ProvisionCredentialsViaCli(sessionId, _sunshineExe, _creds);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"[Sunshine] No se pudo provisionar credenciales: {ex.Message}");
                    }
                }

                EnsureOwnUniqueId();

                if (_vddEnabled)
                {
                    try
                    {
                        SunshineConfigurator.EnableVirtualDisplay(_sunshineExe);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"[Sunshine] No se pudo configurar VDD en apps.json: {ex.Message}");
                    }
                }

                try
                {
                    SunshineConfigurator.ConfigureAppEnvironment(_sunshineExe, _envOverrides);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Sunshine] No se pudo configurar entorno aislado en apps.json: {ex.Message}");
                }

                try
                {
                    SunshineConfigurator.ConfigureSteamEntry(_sunshineExe);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Sunshine] No se pudo configurar la entrada de Steam en apps.json: {ex.Message}");
                }

                try
                {
                    SunshineConfigurator.ConfigurePowerEntries(_sunshineExe);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Sunshine] No se pudieron configurar las entradas Reboot/Power Off en apps.json: {ex.Message}");
                }

                try
                {
                    SunshineConfigurator.ConfigureExtensionApps(_sunshineExe,
                        OpenStreamMS.Services.Extensions.ExtensionManager.Instance?.GetSunshineApps() ?? []);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Sunshine] No se pudieron configurar las apps de extensiones en apps.json: {ex.Message}");
                }

                _configured = true;
            }

            // Pasar el .conf como argv[1] fuerza a Sunshine a no usar %APPDATA% como fuente
            // de configuración/estado. Dentro del conf, file_state/file_apps/pkey/cert son
            // rutas absolutas a la carpeta de la sesión, así la instancia queda totalmente
            // aislada y persistente entre reinicios del servicio.
            var configPath = Path.Combine(Path.GetDirectoryName(_sunshineExe)!, "config", "sunshine.conf");
            var argQuoted  = $"\"{configPath}\"";

            // Marca el final del log ANTES de lanzar: la verificacion del encoder solo
            // mira las lineas del arranque nuevo (Sunshine sondea encoders nada mas
            // arrancar y escribe el veredicto al instante).
            var logMark = CaptureLogMark();

            var result = StartSunshineProcess(sessionId, argQuoted);

            if (result.Status == SunshineRunStatus.Started && result.Pid > 0)
            {
                // Si el sondeo cayo a encode por software (libx264) — porque la sesion
                // estaba bloqueada en ese instante — relanza UNA vez con la sesion ya
                // desbloqueada para forzar la GPU (amdvce/h264_amf). Evita el 4K diente
                // de sierra 60→8 por CPU.
                result = VerifyHardwareEncoderOrRelaunch(sessionId, argQuoted, logMark, result);
                if (result.Pid > 0)
                    StartStateMirror();
            }

            return result;
        }

        private SunshineRunResult UnexpectedExit(int deadPid, int? exitCode)
        {
            var crash = SunshineCrashDetector.TryFindRecentFault(_sunshineExe, deadPid, _lastStartLocal);
            var message = crash ??
                $"Sunshine exited unexpectedly (PID={deadPid}, exit={exitCode?.ToString() ?? "?"}); no recent Application Error event found.";

            Logger.Log($"[Sunshine] {message}");
            return new SunshineRunResult(SunshineRunStatus.UnexpectedExit, 0, message, exitCode);
        }

        private string SunshineLogPath =>
            Path.Combine(Path.GetDirectoryName(_sunshineExe)!, "config", "sunshine.log");

        /// <summary>
        /// Posicion del final del log + sus primeros bytes. Sunshine 2026.9+ rota el log
        /// al arrancar (sunshine.log → .1): si la cabecera cambia, el fichero es nuevo y
        /// hay que leerlo desde 0 (solo con la longitud se saltaria el inicio del log
        /// nuevo si ya supera el tamaño del anterior, que es donde sale el encoder).
        /// </summary>
        private readonly record struct LogMark(long Offset, byte[] Head);

        private const int LogHeadBytes = 256;

        // Sunshine 2026.9+ tarda ~16 s desde el arranque hasta sondear encoders (display
        // manager + enumeracion de pantallas); con 12 s el veredicto salia siempre Unknown.
        private const int EncoderVerdictTimeoutMs = 30_000;

        private LogMark CaptureLogMark()
        {
            try
            {
                if (!File.Exists(SunshineLogPath)) return new LogMark(0, []);
                using var fs = new FileStream(SunshineLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return new LogMark(fs.Length, ReadHead(fs, LogHeadBytes));
            }
            catch { return new LogMark(0, []); }
        }

        private static byte[] ReadHead(FileStream fs, int count)
        {
            var buf = new byte[count];
            fs.Seek(0, SeekOrigin.Begin);
            int n = fs.ReadAtLeast(buf, count, throwOnEndOfStream: false);
            return n == count ? buf : buf[..n];
        }

        /// <summary>
        /// Lanza sunshine.exe en la sesión RDP (SYSTEM → ProcessInSession; debug → directo).
        /// No arranca el state mirror: lo hace el llamante una vez fijado el PID definitivo
        /// para no duplicarlo si hay que relanzar.
        /// </summary>
        private SunshineRunResult StartSunshineProcess(uint sessionId, string argQuoted)
        {
            Logger.Log($"[Sunshine] Lanzando en sesión {sessionId}: {_sunshineExe} {argQuoted}");
            try
            {
                _lastStartLocal = DateTime.Now;
                _cleanExitRecheckPid = null;
                // El código de la ejecución anterior no dice nada del proceso que estamos lanzando:
                // si éste muere, leerlo aquí evitaría atribuirle una salida ajena (p.ej. 1115).
                LastExitCode = null;

                if (WindowsIdentity.GetCurrent().IsSystem)
                {
                    // Producción (SYSTEM): lanzar en la sesión RDP usando ProcessInSession.
                    // Prioridad Normal: Sunshine ya eleva sus hilos de captura/encode por su
                    // cuenta; AboveNormal en todo el proceso coincidio con microsaltos.
                    _sunshinePid = new ProcessInSession().LaunchInSession(
                        sessionId, _sunshineExe, argQuoted, _envOverrides, asSystem: _runAsSystem);
                }
                else
                {
                    // Debug (no SYSTEM): WTSQueryUserToken no está disponible, lanzar directo
                    var psi = new ProcessStartInfo(_sunshineExe, argQuoted)
                    {
                        WorkingDirectory = Path.GetDirectoryName(_sunshineExe),
                        UseShellExecute = _envOverrides is not { Count: > 0 }
                    };

                    if (_envOverrides is { Count: > 0 })
                    {
                        foreach (var (key, value) in _envOverrides)
                            psi.Environment[key] = value;
                    }

                    var p = Process.Start(psi);
                    _sunshinePid = p?.Id ?? 0;
                }

                // Se abre el handle ahora: después de morir ya no se podría leer su código de salida.
                TrackProcess(_sunshinePid);

                if (_sunshinePid > 0)
                    Logger.Info($"[Sunshine] Started with PID {_sunshinePid}");
                else
                    Logger.Error("[Sunshine] Could not launch");

                if (_sunshinePid > 0)
                    _liveCreds = _creds;   // el proceso arrancado ya lleva las credenciales provisionadas

                return _sunshinePid > 0
                    ? new SunshineRunResult(SunshineRunStatus.Started, _sunshinePid)
                    : new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, "Could not launch sunshine.exe.");
            }
            catch (Exception ex)
            {
                Logger.Error($"[Sunshine] Error al lanzar: {ex.Message}");
                _sunshinePid = 0;
                return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, ex.Message);
            }
        }

        private enum EncoderVerdict { Unknown, Hardware, Software }

        /// <summary>
        /// Comprueba el veredicto del sondeo de encoders en el log. Si fue SOFTWARE
        /// (libx264 / "Couldn't find any working encoder"), mata y relanza Sunshine UNA
        /// vez (la sesión ya está desbloqueada → debería encontrar h264_amf). Si fue
        /// hardware o no se pudo determinar, deja el proceso como está.
        /// </summary>
        private SunshineRunResult VerifyHardwareEncoderOrRelaunch(
            uint sessionId, string argQuoted, LogMark logMark, SunshineRunResult current)
        {
            var verdict = WaitForEncoderVerdict(logMark, timeoutMs: EncoderVerdictTimeoutMs);

            if (verdict == EncoderVerdict.Hardware)
            {
                Logger.Log("[Sunshine] Encoder hardware confirmado (amdvce/h264_amf).");
                return current;
            }
            if (verdict == EncoderVerdict.Unknown)
            {
                Logger.Warning("[Sunshine] No se pudo confirmar el encoder en el log; se deja como está.");
                return current;
            }

            Logger.Warning("[Sunshine] El sondeo cayó a encode SOFTWARE (libx264 → 4K diente de sierra). " +
                           "Relanzando una vez con la sesión ya desbloqueada para forzar GPU...");
            try { if (_sunshinePid > 0) KillProcessTree(_sunshinePid); } catch { }
            DetachTrackedProcess();
            _sunshinePid = 0;

            var retryMark = CaptureLogMark();
            var retry = StartSunshineProcess(sessionId, argQuoted);
            if (retry.Status == SunshineRunStatus.Started && retry.Pid > 0)
            {
                var v2 = WaitForEncoderVerdict(retryMark, timeoutMs: EncoderVerdictTimeoutMs);
                if (v2 == EncoderVerdict.Hardware)
                    Logger.Log("[Sunshine] Tras relanzar: encoder hardware confirmado.");
                else
                    Logger.Warning($"[Sunshine] Tras relanzar el encoder sigue sin confirmarse como hardware (verdict={v2}).");
            }
            return retry;
        }

        /// <summary>
        /// Lee las líneas nuevas del sunshine.log (desde <paramref name="from"/>)
        /// hasta detectar si el sondeo eligió hardware (Creating encoder [*_amf]) o
        /// software (libx264 / "Couldn't find any working encoder"), o agotar el timeout.
        /// </summary>
        private EncoderVerdict WaitForEncoderVerdict(LogMark from, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                string chunk = ReadLogFrom(SunshineLogPath, from);
                if (chunk.Length > 0)
                {
                    if (chunk.Contains("Creating encoder [h264_amf]") ||
                        chunk.Contains("Creating encoder [hevc_amf]") ||
                        chunk.Contains("Creating encoder [av1_amf]"))
                        return EncoderVerdict.Hardware;

                    if (chunk.Contains("Couldn't find any working encoder") ||
                        chunk.Contains("[libx264 @"))
                        return EncoderVerdict.Software;
                }
                Thread.Sleep(500);
            }
            return EncoderVerdict.Unknown;
        }

        private static string ReadLogFrom(string path, LogMark from)
        {
            try
            {
                if (!File.Exists(path)) return "";
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long offset = from.Offset;
                if (offset > fs.Length ||
                    (offset > 0 && !ReadHead(fs, from.Head.Length).AsSpan().SequenceEqual(from.Head)))
                    offset = 0;   // log truncado/rotado: fichero nuevo
                fs.Seek(offset, SeekOrigin.Begin);
                using var sr = new StreamReader(fs);
                return sr.ReadToEnd();
            }
            catch { return ""; }
        }

        private static void KillProcessTree(int pid)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
            }
            catch { /* ya muerto o sin acceso */ }
        }

        /// <summary>
        /// Para el host conservando el comportamiento de siempre: flush limpio con un presupuesto
        /// total de hasta 6 s (petición HTTP acotada a 3 s y el resto para que el proceso salga) y
        /// kill como respaldo. Lo usan el Core y el apagado del servicio.
        /// </summary>
        public void Stop() => Stop(graceful: true, timeout: TimeSpan.FromSeconds(6));

        /// <summary>
        /// Para el host. Con <paramref name="graceful"/> le pide que vuelque el estado antes de
        /// matarlo; <paramref name="timeout"/> es el presupuesto TOTAL de esa espera (petición y
        /// salida del proceso); luego el kill es inmediato. Un timeout &lt;= 0 no espera nada.
        /// </summary>
        public void Stop(bool graceful, TimeSpan timeout)
        {
            if (timeout < TimeSpan.Zero) timeout = TimeSpan.Zero;
            _cleanExitRecheckPid = null;

            if (graceful && timeout > TimeSpan.Zero && _sunshinePid > 0 && IsProcessAlive(_sunshinePid))
                RequestGracefulStateFlushAndExit(_sunshinePid, timeout);

            // Volcado final del estado al backup antes de matar el proceso, por si Sunshine
            // tenía cambios sin flushear que el watcher aún no había mirrored.
            MirrorStateToBackup(force: true);
            MirrorTvClientsToBackup();
            StopStateMirror();

            if (_sunshinePid <= 0) return;
            try
            {
                using var process = Process.GetProcessById(_sunshinePid);
                if (!process.HasExited)
                {
                    process.Kill();
                    Logger.Log($"[Sunshine] Proceso {_sunshinePid} detenido");
                }
            }
            catch { /* ya terminó */ }
            DetachTrackedProcess();
            LastExitCode = null;   // lo paramos nosotros: no es una salida que haya que clasificar
            _sunshinePid = 0;
            _lastStartLocal = DateTime.MinValue;
        }

        /// <summary>
        /// Fuerza un mirror del <c>sunshine_state.json</c> activo al backup persistente
        /// sin tocar el proceso.
        /// </summary>
        public void FlushStateMirror()
        {
            MirrorStateToBackup(force: true);
        }

        /// <summary>
        /// Sustituye las credenciales del panel con las que se vuelve a provisionar el host.
        /// Lo usa el proveedor tras rotarlas en <c>sunshine_state.json</c>: si no, el siguiente
        /// arranque reescribiría el fichero con la contraseña vieja y la rotación se perdería.
        /// </summary>
        public void UpdateCredentials(SunshineConfigurator.SunshineCredentials credentials)
        {
            _creds = credentials;
            // El manager ya provisionó una vez: si no se rearma, el proximo arranque seguiria
            // usando la pareja del state (posiblemente la vieja) sin volver a aplicar --creds.
            _configured = false;
        }

        /// <summary>
        /// Fuerza el volcado del state activo al backup. Tras rotar credenciales hay que hacerlo:
        /// el siguiente arranque restaura del backup y, si se quedó atrás, deshace la rotación.
        /// </summary>
        internal void SyncStateToBackup() => MirrorStateToBackup(force: true);

        /// <summary>Solo pruebas: simula el código ya leído de un proceso muerto.</summary>
        internal void SetLastExitCodeForTests(int? exitCode) => LastExitCode = exitCode;

        /// <summary>
        /// Código de salida del host si ya murió y se pudo leer, sin relanzarlo ni soltar el handle
        /// (el siguiente <see cref="EnsureRunning"/> lo vuelve a leer igual). Null si el proceso vive,
        /// si no hay handle propio (proceso adoptado tras reiniciar el servicio) o si el sistema no lo da.
        /// </summary>
        internal int? TryReadExitCode()
        {
            try
            {
                if (_trackedProcess is null || !_trackedProcess.HasExited) return null;
                return _trackedProcess.ExitCode;
            }
            catch
            {
                return null;
            }
        }

        private void RequestGracefulStateFlushAndExit(int pid, TimeSpan timeout)
        {
            if (_liveCreds is null || _cfg.StreamPort <= 0)
                return;

            // El sondeo HTTP nunca debe comerse mas tiempo que la espera total pactada, y lo que
            // tarde se descuenta de la espera de la salida: el presupuesto es el total.
            var httpTimeout = timeout < TimeSpan.FromSeconds(3) ? timeout : TimeSpan.FromSeconds(3);
            var elapsed = Stopwatch.StartNew();

            try
            {
                using var handler = new HttpClientHandler
                {
                    ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                    AllowAutoRedirect = false,
                };
                using var http = new HttpClient(handler) { Timeout = httpTimeout };
                using var req = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"https://127.0.0.1:{_cfg.StreamPort + 1}/api/restart");

                var basic = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes($"{_liveCreds.Username}:{_liveCreds.PlainPassword}"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);

                using var cts = new CancellationTokenSource(httpTimeout);
                using var resp = http.Send(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                Logger.Log($"[Sunshine] /api/restart solicitado antes de parar (HTTP {(int)resp.StatusCode}) para flushear state.");

                var remaining = timeout - elapsed.Elapsed;
                if (remaining > TimeSpan.Zero && WaitForProcessExit(pid, remaining))
                    Logger.Log($"[Sunshine] Proceso {pid} salió limpiamente tras flush de state.");
                else
                    Logger.Warning($"[Sunshine] El proceso {pid} no salió tras /api/restart; se usará kill como fallback.");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Sunshine] No se pudo solicitar flush limpio antes de parar: {ex.Message}");
            }
        }

        internal static bool WaitForProcessExit(
            int pid, TimeSpan timeout, Func<int, Process>? openProcess = null)
        {
            openProcess ??= Process.GetProcessById;

            Process process;
            try
            {
                process = openProcess(pid);
            }
            catch (ArgumentException)
            {
                // GetProcessById lanza ArgumentException cuando el proceso ya no existe: terminó
                // antes de abrir el handle de espera, así que la salida limpia ya ocurrió.
                return true;
            }
            catch
            {
                // Sin poder abrir el proceso no hay prueba de que haya volcado el estado: se
                // informa que no salió limpio y el llamante mata igualmente.
                return false;
            }

            using (process)
            {
                try
                {
                    return process.WaitForExit(timeout);
                }
                catch
                {
                    // Acceso denegado u otro estado que Windows no deja consultar: no se puede
                    // confirmar que el proceso haya salido.
                    return false;
                }
            }
        }

        /// <summary>Código de salida de <c>sunshine.exe</c> cuando el cierre lo pidió el usuario.</summary>
        private const int QuitExitCode = 1115;   // ERROR_SHUTDOWN_IN_PROGRESS
        private const int CleanExitCode = 0;

        /// <summary>
        /// Un reinicio pedido dentro de los primeros segundos es un bucle de fallo, no una orden:
        /// se clasifica como caída para que el límite de reintentos lo pare.
        /// </summary>
        private static readonly TimeSpan StartupWindow = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Interpreta el código de salida del host. Salida 0 solo cuenta como reinicio si el
        /// proceso llegó a arrancar del todo y la sesión de Windows del puesto sigue viva con su
        /// usuario iniciado: uno que sale con 0 al segundo es un bucle de fallo, y salir con 0
        /// porque Windows cerró la sesión (WM_ENDSESSION) no es una orden del panel.
        /// </summary>
        internal static SunshineRunStatus ClassifyExit(int? exitCode, TimeSpan uptime, bool sessionStillSignedIn) => exitCode switch
        {
            QuitExitCode  => SunshineRunStatus.StoppedByUser,
            CleanExitCode when uptime > StartupWindow && sessionStillSignedIn => SunshineRunStatus.RestartRequested,
            _ => SunshineRunStatus.UnexpectedExit,
        };

        internal void TrackProcess(int pid)
        {
            DetachTrackedProcess();
            if (pid <= 0) return;
            try
            {
                _trackedProcess = Process.GetProcessById(pid);
                // GetProcessById no abre ningún handle: sin pedirlo aquí, ExitCode lanza cuando el
                // proceso ya ha muerto y toda salida pasaría por caída.
                _ = _trackedProcess.SafeHandle;
            }
            catch
            {
                DetachTrackedProcess();
            }
        }

        private void DetachTrackedProcess()
        {
            try { _trackedProcess?.Dispose(); } catch { }
            _trackedProcess = null;
        }

        /// <summary>
        /// Lee el código de salida del proceso seguido y suelta el handle. Null cuando no hay
        /// handle (proceso adoptado tras un reinicio del servicio) o el sistema no lo da.
        /// </summary>
        private int? ReadExitCodeAndDetach()
        {
            int? code = null;
            try
            {
                if (_trackedProcess is not null && _trackedProcess.HasExited)
                    code = _trackedProcess.ExitCode;
            }
            catch { }
            finally { DetachTrackedProcess(); }
            return code;
        }

        static bool IsProcessAlive(int pid)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                return !p.HasExited;
            }
            catch { return false; }
        }

        /// <summary>
        /// Provisiona usuario/contraseña del panel ejecutando <c>sunshine.exe "&lt;conf&gt;" --creds user pass</c>.
        /// Sunshine escribe el archivo (en SU formato y en SU path resuelto) y termina; así garantizamos
        /// que el state file que Sunshine leerá al arrancar de verdad contiene exactamente estas credenciales,
        /// sin depender de que nuestra escritura JSON coincida con su parser.
        /// <para>
        /// Sunshine &gt;=2026.x al ejecutar <c>--creds</c> reescribe TODO el state file con solo
        /// username/salt/password, eliminando <c>root.named_devices</c> (pareos Moonlight) y
        /// <c>root.uniqueid</c>. Capturamos el subarbol <c>root</c> antes y lo restauramos despues,
        /// para que los dispositivos emparejados sobrevivan a cada arranque de la sesion.
        /// </para>
        /// </summary>
        /// <summary>
        /// Entrecomilla un argumento con las reglas de CommandLineToArgvW (las barras solo se
        /// doblan delante de una comilla), igual que hace ProcessStartInfo.ArgumentList.
        /// </summary>
        private static string QuoteArg(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0) return arg;
            var sb = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                sb.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
                backslashes = 0;
            }
            return sb.Append('\\', backslashes * 2).Append('"').ToString();
        }

        private static void ProvisionCredentialsViaCli(
            uint sessionId, string sunshineExe, SunshineConfigurator.SunshineCredentials creds)
        {
            var configPath = Path.Combine(Path.GetDirectoryName(sunshineExe)!, "config", "sunshine.conf");
            var stateFile  = Path.Combine(Path.GetDirectoryName(sunshineExe)!, "config", "sunshine_state.json");

            JsonNode? preservedRoot = CaptureStateRoot(stateFile);

            if (WindowsIdentity.GetCurrent().IsSystem)
            {
                // Como el usuario de la sesión, igual que Sunshine. Nunca como SYSTEM: el exe vive
                // en la carpeta de la instancia, y un sunshine.exe o una DLL puestos ahí por otro
                // ejecutarían código con todos los privilegios del equipo.
                var launcher = new ProcessInSession();
                int pid = launcher.LaunchInSession(sessionId, sunshineExe,
                    $"{QuoteArg(configPath)} --creds {QuoteArg(creds.Username)} {QuoteArg(creds.PlainPassword)}",
                    waitForExit: true, waitTimeoutMs: 15_000);
                if (launcher.ExitCode is not { } code)
                {
                    try { KillProcessTree(pid); } catch { }
                    throw new TimeoutException("sunshine.exe --creds no terminó en 15 s");
                }
                if (code != 0)
                    throw new Exception($"sunshine.exe --creds devolvió exit code {code}");

                RestoreStateRoot(stateFile, preservedRoot);
                Logger.Log($"[Sunshine] Credenciales provisionadas vía --creds en la sesión {sessionId} (user={creds.Username})");
                return;
            }

            // Debug (no SYSTEM): ya corre como un usuario normal.
            var psi = new ProcessStartInfo
            {
                FileName               = sunshineExe,
                WorkingDirectory       = Path.GetDirectoryName(sunshineExe),
                UseShellExecute        = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true,
            };
            psi.ArgumentList.Add(configPath);
            psi.ArgumentList.Add("--creds");
            psi.ArgumentList.Add(creds.Username);
            psi.ArgumentList.Add(creds.PlainPassword);

            using var p = Process.Start(psi)
                ?? throw new Exception("No se pudo lanzar sunshine.exe --creds");

            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();

            if (!p.WaitForExit(15_000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException("sunshine.exe --creds no terminó en 15 s");
            }

            if (!string.IsNullOrWhiteSpace(stdout))
                Logger.Log($"[Sunshine] --creds stdout: {stdout.Trim()}");
            if (!string.IsNullOrWhiteSpace(stderr))
                Logger.Log($"[Sunshine] --creds stderr: {stderr.Trim()}");

            if (p.ExitCode != 0)
                throw new Exception($"sunshine.exe --creds devolvió exit code {p.ExitCode}");

            RestoreStateRoot(stateFile, preservedRoot);

            Logger.Log($"[Sunshine] Credenciales provisionadas vía --creds (user={creds.Username})");
        }

        /// <summary>
        /// Lee <c>sunshine_state.json</c> y devuelve un clon del subarbol <c>root</c>
        /// (uniqueid + named_devices). Null si no existe o no se puede parsear.
        /// </summary>
        private static JsonNode? CaptureStateRoot(string stateFile)
        {
            try
            {
                if (!File.Exists(stateFile)) return null;
                if (JsonNode.Parse(File.ReadAllText(stateFile)) is not JsonObject root) return null;
                return root["root"]?.DeepClone();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Reinyecta el subarbol <c>root</c> capturado antes de <c>--creds</c> en el
        /// state file que Sunshine acaba de reescribir. Si el snapshot es null no toca
        /// nada (primer arranque sin pareos previos).
        /// </summary>
        private static void RestoreStateRoot(string stateFile, JsonNode? preservedRoot)
        {
            if (preservedRoot is null) return;

            try
            {
                if (!File.Exists(stateFile))
                {
                    Logger.Warning("[Sunshine] sunshine_state.json no existe tras --creds; no se restaura root.");
                    return;
                }

                if (JsonNode.Parse(File.ReadAllText(stateFile)) is not JsonObject state)
                {
                    Logger.Warning("[Sunshine] sunshine_state.json no es JSON valido tras --creds; no se restaura root.");
                    return;
                }

                // Restauramos siempre que el snapshot capturado antes de --creds tenga
                // dispositivos: --creds puede escribir root con named_devices ausente, ""
                // (Boost.PropertyTree array vacío) o array vacío [], y en cualquiera de
                // esos casos hay que reinyectar el snapshot para no perder pareos.
                int preservedCount =
                    (preservedRoot is JsonObject prevObj && prevObj["named_devices"] is JsonArray prevArr)
                        ? prevArr.Count
                        : 0;

                int newCount =
                    (state["root"] is JsonObject newRoot && newRoot["named_devices"] is JsonArray newArr)
                        ? newArr.Count
                        : 0;

                // Si --creds dejó al menos los mismos devices que teníamos, respetar.
                if (preservedCount == 0 || newCount >= preservedCount)
                {
                    Logger.Log($"[Sunshine] sunshine_state.json: root tras --creds OK (preserved={preservedCount}, new={newCount}); sin restaurar.");
                    return;
                }

                state["root"] = preservedRoot.DeepClone();
                File.WriteAllText(
                    stateFile,
                    state.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

                Logger.Log($"[Sunshine] sunshine_state.json: root restaurado tras --creds (named_devices={preservedCount}, eran={newCount}).");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Sunshine] No se pudo restaurar root tras --creds: {ex.Message}");
            }
        }

        /// <summary>
        /// Si otra sesión ya usa el <c>uniqueid</c> de esta (heredado de la plantilla o del
        /// backup de otra sesión en versiones anteriores), le pone uno nuevo antes de arrancar
        /// Sunshine y lo copia a los backups. Los pareos se conservan, pero Moonlight verá un
        /// equipo nuevo para esta sesión.
        /// </summary>
        internal void EnsureOwnUniqueId()
        {
            try
            {
                var path = ActiveStatePath;
                var state = File.Exists(path)
                    ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()
                    : new JsonObject();

                if (state["root"] is not JsonObject root)
                {
                    root = new JsonObject();
                    state["root"] = root;
                }

                var current = root["uniqueid"]?.GetValue<string>();
                if (string.IsNullOrEmpty(current))
                {
                    // Un state recien provisionado (--creds borra root) o nunca guardado no tiene
                    // uniqueid. Sin id propio el sondeo no puede verificar la instancia, asi que se
                    // fija ANTES del lanzamiento; Sunshine lo conserva y el backup lo replica.
                    var generated = Guid.NewGuid().ToString().ToUpperInvariant();
                    root["uniqueid"] = generated;
                    WriteStateFile(path, state);
                    Logger.Log("[Sunshine] sunshine_state.json sin uniqueid: se genera uno propio antes de arrancar.");
                    MirrorStateToBackup(force: true);
                    EnsureUniqueIdInBackups(path, generated);
                    return;
                }

                if (_uniqueIdTaken is null || !_uniqueIdTaken(current))
                    return;

                var fresh = Guid.NewGuid().ToString().ToUpperInvariant();
                root["uniqueid"] = fresh;
                WriteStateFile(path, state);
                Logger.Warning($"[Sunshine] Another session was using the same uniqueid ({current}); this one changes to {fresh}. " +
                               "In Moonlight it will appear as a new host.");
                MirrorStateToBackup(force: true);
                EnsureUniqueIdInBackups(path, fresh);
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Sunshine] No se pudo comprobar el uniqueid: {ex.Message}");
            }
        }

        /// <summary>
        /// Copia el <c>uniqueid</c> a los backups existentes. El mirror normal puede negarse a
        /// copiar el state (preserva un backup con named_devices) y entonces el siguiente arranque
        /// restauraria otro id: Moonlight volveria a ver un host distinto.
        /// </summary>
        private void EnsureUniqueIdInBackups(string activePath, string uniqueId)
        {
            foreach (var target in GetStatePathCandidates())
            {
                if (string.Equals(target, activePath, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (!File.Exists(target)) continue;
                    if (JsonNode.Parse(File.ReadAllText(target)) is not JsonObject state) continue;

                    if (state["root"] is not JsonObject root)
                    {
                        root = new JsonObject();
                        state["root"] = root;
                    }

                    if (string.Equals(root["uniqueid"]?.GetValue<string>(), uniqueId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    root["uniqueid"] = uniqueId;
                    WriteStateFile(target, state);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Sunshine] No se pudo sincronizar el uniqueid al backup {target}: {ex.Message}");
                }
            }
        }

        private static void WriteStateFile(string path, JsonObject state)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, state.ToJsonString(
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }

        /// <summary>
        /// Lee el <c>uniqueid</c> del <c>sunshine_state.json</c> indicado. Null si no lo tiene.
        /// </summary>
        public static string? ReadUniqueId(string stateFile)
        {
            try
            {
                if (!File.Exists(stateFile)) return null;
                return (JsonNode.Parse(File.ReadAllText(stateFile)) as JsonObject)?["root"]?["uniqueid"]?.GetValue<string>();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Si existe un <c>sunshine_state.json</c> en la ubicación persistente fuera del
        /// instance dir, lo copia a la carpeta config de Sunshine antes de arrancar. Así
        /// los pareos Moonlight (<c>named_devices</c>) y demás estado sobreviven a:
        /// reinicios del servicio, recreación de la sesión RDP y borrados accidentales del
        /// instance dir.
        /// </summary>
        private void RestoreStateBackup()
        {
            try
            {
                var backup = GetBestRestoreCandidate();
                if (backup is null)
                {
                    Logger.Log("[Sunshine] No hay backup util de sunshine_state.json para restaurar.");
                    return;
                }

                var activePath = ActiveStatePath;
                Directory.CreateDirectory(Path.GetDirectoryName(activePath)!);
                var active = ReadStateSnapshot(activePath);

                // Compare useful state instead of file size: credentials and paired
                // devices are what must survive restarts and accidental recreation.
                if (!ShouldRestoreState(active, backup))
                {
                    Logger.Log($"[Sunshine] sunshine_state.json activo conserva estado suficiente (devices={active.NamedDeviceCount}, creds={active.HasCredentials}); no se restaura.");
                    return;
                }

                File.Copy(backup.Path, activePath, overwrite: true);
                Logger.Log($"[Sunshine] sunshine_state.json restaurado desde backup (devices={backup.NamedDeviceCount}, creds={backup.HasCredentials}): {backup.Path} -> {activePath}");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Sunshine] No se pudo restaurar sunshine_state.json: {ex.Message}");
            }
        }

        private StateSnapshot? GetBestRestoreCandidate()
        {
            // Solo los backups de esta sesión (por Guid y por identidad). Antes, sin ninguno, se
            // tomaba el único que hubiera en %ProgramData%\OpenStreamMS\state aunque fuera de
            // otra sesión: la nueva heredaba su uniqueid y sus pareos, y Moonlight veía las dos
            // como el mismo equipo.
            var candidates = GetStatePathCandidates()
                .Select(ReadStateSnapshot)
                .Where(IsUsableStateBackup)
                .ToList();

            return candidates
                .OrderByDescending(c => c.HasNamedDevicesKey)
                .ThenByDescending(c => c.LastWriteUtc)
                .ThenByDescending(c => IsPrimaryStatePath(c.Path))
                .ThenByDescending(c => c.NamedDeviceCount)
                .ThenByDescending(c => c.HasCredentials)
                .FirstOrDefault();
        }

        private IEnumerable<string> GetStatePathCandidates()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var path in new[] { _statePersistPath, _stateAliasPath })
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (seen.Add(path))
                    yield return path;
            }
        }

        private bool IsPrimaryStatePath(string path) =>
            !string.IsNullOrWhiteSpace(_statePersistPath) &&
            string.Equals(path, _statePersistPath, StringComparison.OrdinalIgnoreCase);

        private static bool ShouldRestoreState(StateSnapshot active, StateSnapshot backup)
        {
            if (!active.Exists || !active.ValidJson) return true;
            // named_devices presente (aunque sea "" o []) es estado deliberado de
            // Sunshine. Lo respetamos salvo que el backup sea más reciente: eso indica
            // que el activo es una copia vieja/vacía del instance dir.
            if (backup.HasNamedDevicesKey)
            {
                if (!active.HasNamedDevicesKey) return true;
                if (backup.LastWriteUtc > active.LastWriteUtc.AddMilliseconds(100) &&
                    !SameNamedDeviceState(active, backup))
                    return true;
            }

            if (backup.HasCredentials && !active.HasCredentials && !active.HasNamedDevicesKey)
                return true;

            return false;
        }

        private static bool SameNamedDeviceState(StateSnapshot a, StateSnapshot b) =>
            a.HasNamedDevicesKey == b.HasNamedDevicesKey &&
            a.HasNamedDevicesArray == b.HasNamedDevicesArray &&
            a.NamedDeviceCount == b.NamedDeviceCount;

        private static bool IsUsableStateBackup(StateSnapshot state) =>
            state.Exists && state.ValidJson && (state.HasCredentials || state.HasNamedDevicesKey);

        private static StateSnapshot ReadStateSnapshot(string path)
        {
            if (!File.Exists(path))
                return new StateSnapshot(path, false, false, false, false, false, 0, 0, DateTime.MinValue);

            var info = new FileInfo(path);
            var validJson = false;
            var hasCredentials = false;
            var hasNamedDevicesKey = false;
            var hasNamedDevicesArray = false;
            var namedDeviceCount = 0;

            try
            {
                if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject root)
                {
                    validJson = true;
                    hasCredentials =
                        HasJsonString(root, "username") &&
                        HasJsonString(root, "salt") &&
                        HasJsonString(root, "password");

                    if (root["root"] is JsonObject rootObj && rootObj.ContainsKey("named_devices"))
                    {
                        // Sunshine usa Boost.PropertyTree: cuando se borra el último device,
                        // named_devices se serializa como "" (string vacío), no como []. Hay
                        // que distinguir "key ausente" (estado corrupto/inicial) de "key presente
                        // con 0 devices" (intención del usuario tras borrar todos los pareos).
                        hasNamedDevicesKey = true;
                        if (rootObj["named_devices"] is JsonArray devices)
                        {
                            hasNamedDevicesArray = true;
                            namedDeviceCount = devices.Count;
                        }
                    }
                }
            }
            catch
            {
                validJson = false;
            }

            return new StateSnapshot(
                path,
                true,
                validJson,
                hasCredentials,
                hasNamedDevicesKey,
                hasNamedDevicesArray,
                namedDeviceCount,
                info.Length,
                info.LastWriteTimeUtc);
        }

        private static bool HasJsonString(JsonObject obj, string key) =>
            obj[key] is JsonValue value &&
            value.TryGetValue<string>(out var text) &&
            !string.IsNullOrWhiteSpace(text);

        private sealed record StateSnapshot(
            string Path,
            bool Exists,
            bool ValidJson,
            bool HasCredentials,
            bool HasNamedDevicesKey,
            bool HasNamedDevicesArray,
            int NamedDeviceCount,
            long Length,
            DateTime LastWriteUtc);

        /// <summary>
        /// Arranca un FileSystemWatcher sobre el <c>sunshine_state.json</c> activo: cada vez
        /// que Sunshine lo reescribe (p.ej. un pareo nuevo desde Moonlight) lo replicamos a
        /// la ubicación persistente. Hace un mirror inicial inmediato por si Sunshine ya
        /// había escrito antes de armar el watcher (durante <c>--creds</c>).
        /// </summary>
        private void StartStateMirror()
        {
            var targets = GetStatePathCandidates().ToList();
            if (targets.Count == 0) return;

            try
            {
                var activePath = ActiveStatePath;
                var dir = Path.GetDirectoryName(activePath)!;
                Directory.CreateDirectory(dir);
                foreach (var target in targets)
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                StopStateMirror();

                _stateWatcher = new FileSystemWatcher(dir, "sunshine_state.json")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime | NotifyFilters.FileName,
                    EnableRaisingEvents = true,
                };
                _stateWatcher.Changed += OnStateChanged;
                _stateWatcher.Created += OnStateChanged;
                _stateWatcher.Renamed += OnStateChanged;

                MirrorStateToBackup(force: true);

                // Safety net: polling cada 5 s. FileSystemWatcher en Windows
                // puede perder eventos si el buffer se desborda durante un burst
                // (p.ej. múltiples escrituras de Sunshine al emparejar). El poll
                // detecta cambios por mtime y compensa.
                _statePollTimer = new System.Threading.Timer(
                    _ => MirrorStateToBackupIfStale(),
                    null,
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(5));

                Logger.Log($"[Sunshine] Mirror de sunshine_state.json activo: {string.Join(", ", targets)}");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Sunshine] No se pudo iniciar mirror de sunshine_state.json: {ex.Message}");
            }
        }

        private void OnStateChanged(object sender, FileSystemEventArgs e) =>
            MirrorStateToBackup();

        private void StopStateMirror()
        {
            if (_statePollTimer is not null)
            {
                try { _statePollTimer.Dispose(); } catch { }
                _statePollTimer = null;
            }
            if (_stateWatcher is null) return;
            try
            {
                _stateWatcher.EnableRaisingEvents = false;
                _stateWatcher.Changed -= OnStateChanged;
                _stateWatcher.Created -= OnStateChanged;
                _stateWatcher.Renamed -= OnStateChanged;
                _stateWatcher.Dispose();
            }
            catch { }
            _stateWatcher = null;
        }

        /// <summary>
        /// Mirror sólo si el archivo activo es más reciente que el backup.
        /// Llamado por el timer de polling como safety net contra eventos
        /// perdidos del FileSystemWatcher.
        /// </summary>
        private void MirrorStateToBackupIfStale()
        {
            MirrorTvClientsToBackup();
            var targets = GetStatePathCandidates().ToList();
            if (targets.Count == 0) return;
            try
            {
                var activePath = ActiveStatePath;
                if (!File.Exists(activePath)) return;

                var activeUtc = File.GetLastWriteTimeUtc(activePath);
                if (targets.Any(target =>
                    !File.Exists(target) ||
                    activeUtc > File.GetLastWriteTimeUtc(target)))
                {
                    MirrorStateToBackup(force: true);
                }
            }
            catch { /* poll silencioso */ }
        }

        /// <summary>
        /// Copia los TVs emparejados al lado del backup de <c>sunshine_state.json</c> cuando el
        /// activo es más reciente, para que sobrevivan a la recreación del instance dir igual que
        /// los clientes Moonlight.
        /// </summary>
        private void MirrorTvClientsToBackup()
        {
            var backups = GetTvClientsBackupPaths().ToList();
            if (backups.Count == 0) return;
            try
            {
                var active = ActiveTvClientsPath;
                if (!File.Exists(active)) return;
                var activeUtc = File.GetLastWriteTimeUtc(active);
                foreach (var backup in backups)
                {
                    if (File.Exists(backup) && File.GetLastWriteTimeUtc(backup) >= activeUtc) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Copy(active, backup, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Sunshine] No se pudo copiar {TvClientsFileName} a backup: {ex.Message}");
            }
        }

        /// <summary>
        /// Restaura los TVs emparejados desde el backup más reciente si falta el activo o es más antiguo.
        /// </summary>
        private void RestoreTvClientsBackup()
        {
            try
            {
                var backup = GetTvClientsBackupPaths()
                    .Where(File.Exists)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (backup is null) return;

                var active = ActiveTvClientsPath;
                if (File.Exists(active) && File.GetLastWriteTimeUtc(active) >= File.GetLastWriteTimeUtc(backup))
                    return;

                Directory.CreateDirectory(Path.GetDirectoryName(active)!);
                File.Copy(backup, active, overwrite: true);
                Logger.Log($"[Sunshine] {TvClientsFileName} restaurado desde backup: {backup}");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Sunshine] No se pudo restaurar {TvClientsFileName}: {ex.Message}");
            }
        }

        private IEnumerable<string> GetTvClientsBackupPaths() =>
            GetStatePathCandidates()
                .Select(p => Path.Combine(Path.GetDirectoryName(p)!, TvClientsFileName));

        private void MirrorStateToBackup(bool force = false)
        {
            var targets = GetStatePathCandidates().ToList();
            if (targets.Count == 0) return;

            lock (_mirrorLock)
            {
                try
                {
                    var activePath = ActiveStatePath;
                    var activeState = ReadStateSnapshot(activePath);
                    if (!activeState.Exists) return;

                    if (!activeState.ValidJson)
                    {
                        Logger.Warning("[Sunshine] Mirror omitido: sunshine_state.json activo no es JSON valido.");
                        return;
                    }

                    var targetStates = targets.Select(ReadStateSnapshot).ToList();
                    // Sólo preservamos el backup cuando el activo NO tiene la clave
                    // named_devices (corrupto/sin inicializar). Si el activo trae la clave
                    // — aunque venga vacía como "" (Sunshine serializa así un array sin
                    // elementos vía Boost.PropertyTree) o como [] — refleja la voluntad
                    // del usuario y debe sobrescribir el backup.
                    if (!activeState.HasNamedDevicesKey && targetStates.Any(t => t.HasNamedDevicesKey))
                    {
                        Logger.Warning("[Sunshine] Mirror omitido: activo sin named_devices y backup con named_devices; backup preservado.");
                        return;
                    }

                    var now = DateTime.UtcNow;
                    if (!force && (now - _lastMirrorUtc).TotalMilliseconds < 250) return;

                    System.Threading.Thread.Sleep(50);

                    foreach (var target in targets)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                        Exception? lastErr = null;
                        for (int attempt = 0; attempt < 3; attempt++)
                        {
                            try
                            {
                                File.Copy(activePath, target, overwrite: true);
                                lastErr = null;
                                break;
                            }
                            catch (IOException ex)
                            {
                                lastErr = ex;
                                System.Threading.Thread.Sleep(100);
                            }
                        }

                        if (lastErr is not null)
                            Logger.Warning($"[Sunshine] Mirror de state.json bloqueado tras 3 intentos ({target}): {lastErr.Message}");
                    }

                    _lastMirrorUtc = now;
                }
                catch (IOException) { /* archivo en uso, proximo evento lo cogera */ }
                catch (Exception ex)
                {
                    Logger.Warning($"[Sunshine] Error copiando sunshine_state.json a backup: {ex.Message}");
                }
            }
        }
    }
}
