using System;
using System.IO;
using System.Text.Json;

namespace OpenStreamMS.Core.Helpers
{
    public class StreamUserConfig
    {
        public string Username { get; set; } = "";
        public string Domain   { get; set; } = ".";
        public string Password { get; set; } = "";
    }

    public class ServiceConfig
    {
        public StreamUserConfig StreamUser   { get; set; } = new();
        public string SunshineExePath        { get; set; } = "";
        /// <summary>true → mstsc se lanza minimizado/oculto.</summary>
        public bool RdpBackground            { get; set; } = true;
        /// <summary>true → parchea apps.json de Sunshine con virtual-display.</summary>
        public bool VddEnabled               { get; set; } = false;
        /// <summary>
        /// Cliente RDP para crear la sesion: "freerdp" (recomendado) o "mstsc".
        /// mstsc NO funciona lanzado desde el servicio (Session 0 es no-interactiva
        /// desde Vista: mstsc es GUI, se queda colgado sin window station y agota el
        /// timeout de 30 s antes de caer a FreeRDP). wfreerdp es consola y corre
        /// headless en Session 0. Requiere un wfreerdp con H264/AVC444 (build con
        /// WITH_MEDIA_FOUNDATION=ON) para decodificar por GPU; el binario antiguo sin
        /// H264 forzaba RemoteFX progressive por CPU y a 4K oscilaba 60→8 fps.
        /// </summary>
        public string RdpClient              { get; set; } = "freerdp";
        /// <summary>Puerto en que escucha la API REST (defecto: 5000).</summary>
        public int ApiPort                   { get; set; } = 5000;
        /// <summary>
        /// Desde dónde se abren el panel y la API: "local" (solo este PC), "lan" (este PC y las redes
        /// locales; por defecto) o "any" (cualquier red). Se cambia desde el panel (Ajustes → Red).
        /// </summary>
        public string PanelAccess            { get; set; } = PanelNetworkAccess.Default;
        /// <summary>
        /// Nivel mínimo de log para todo OpenStreamMS y sus Sunshine: "Info", "Warning",
        /// "Error" u "Off" (nada). Se cambia desde el panel (Más → Ajustes).
        /// </summary>
        public string LogLevel               { get; set; } = "Error";

        /// <summary>Nivel de log efectivo (Error, el de por defecto, si el valor guardado no es válido).</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public OpenStreamMS.Services.LogThreshold LogThreshold =>
            OpenStreamMS.Services.Logger.ParseThreshold(LogLevel) ?? OpenStreamMS.Services.LogThreshold.Error;

        // ── Autenticación ────────────────────────────────────────────────────
        /// <summary>
        /// Nombre de usuario del administrador de la web/API.
        /// Vacío = primera ejecución, se solicitará configuración inicial.
        /// </summary>
        public string AdminUsername          { get; set; } = "";
        /// <summary>Hash SHA-256 de "username:password" (minúsculas).</summary>
        public string AdminPasswordHash      { get; set; } = "";
        /// <summary>Clave secreta HMAC para firmar los tokens de sesión.</summary>
        public string AuthSecret             { get; set; } = "";
        /// <summary>
        /// Versión de las novedades del panel (WHATS_NEW_VERSION de whatsnew.js) que el administrador
        /// pidió no volver a mostrar. Vale para cualquier navegador; con una versión nueva vuelven a salir.
        /// </summary>
        public string WhatsNewDismissed      { get; set; } = "";
        /// <summary>
        /// Último tema elegido en el panel (theme.js). El panel lo guarda en cada navegador; aquí se
        /// copia para que el HUD de las sesiones, que tiene su propio navegador, use el mismo.
        /// </summary>
        public string PanelTheme             { get; set; } = "system";
        /// <summary>
        /// Si el panel mira en GitHub, como mucho cada 6 h, si hay una versión nueva de OpenStreamMS.
        /// Se cambia desde Acerca de. "Buscar ahora" funciona aunque esté desactivado.
        /// </summary>
        public bool CheckForUpdates          { get; set; } = true;
        /// <summary>Versión nueva que el administrador pidió no volver a anunciar en la barra ("" = ninguna).</summary>
        public string UpdateDismissed        { get; set; } = "";
        /// <summary>
        /// Medir el uso de CPU, GPU y encoder para el panel y el HUD (SystemMetrics). Aun activado,
        /// solo se mide mientras alguien los mira; desactivado no se mide nunca.
        /// </summary>
        public bool UsageMonitoring          { get; set; } = true;
        /// <summary>
        /// Icono de OpenStreamMS en la bandeja del sistema. Apagado, el de la consola sigue en marcha
        /// sin icono (presenta los puestos) y el de las demás sesiones se cierra.
        /// </summary>
        public bool TrayIcon                 { get; set; } = true;
        /// <summary>El icono también en las sesiones de stream y los puestos, no solo en el escritorio de este PC.</summary>
        public bool TrayIconInSessions       { get; set; } = true;


        private static readonly JsonSerializerOptions JsonOpts =
            new() { WriteIndented = true };

        private static readonly string ConfigFile =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "service.config.json");

        public static ServiceConfig Load()
        {
            if (!File.Exists(ConfigFile))
            {
                var def = new ServiceConfig
                {
                    StreamUser = new StreamUserConfig
                    {
                        Username = "streamuser",
                        Domain   = ".",
                        Password = "ChangeMe123!"
                    },
                    SunshineExePath = Path.Combine(
                        AppDomain.CurrentDomain.BaseDirectory, "Sunshine", "sunshine.exe"),
                    RdpBackground = true,
                    VddEnabled    = false,
                };
                File.WriteAllText(ConfigFile, JsonSerializer.Serialize(def, JsonOpts));
                SecureFile.RestrictToAdmins(ConfigFile);
                Console.WriteLine($"[Config] Creado config por defecto en: {ConfigFile}");
                return def;
            }

            var cfg = JsonSerializer.Deserialize<ServiceConfig>(File.ReadAllText(ConfigFile))
                      ?? throw new InvalidOperationException("Config inválida");

            if (!Path.IsPathRooted(cfg.SunshineExePath))
                cfg.SunshineExePath = Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory, cfg.SunshineExePath);


            return cfg;
        }

        /// <summary>Persiste la configuración actual en service.config.json.</summary>
        public void Save()
        {
            var json = JsonSerializer.Serialize(this, JsonOpts);
            // Temporal + cambio de nombre: un corte a mitad de escritura no deja el fichero
            // truncado (el servicio no arrancaría). El lock evita que dos guardados choquen.
            lock (SaveLock)
            {
                var tmp = ConfigFile + ".tmp";
                File.WriteAllText(tmp, json);
                SecureFile.RestrictToAdmins(tmp);   // lleva el hash y el secreto: protegido antes de ocupar su sitio
                File.Move(tmp, ConfigFile, overwrite: true);
            }
        }

        private static readonly object SaveLock = new();

        public static string FilePath => ConfigFile;

        private const string RegistryKey = @"SOFTWARE\OpenStreamMS";

        /// <summary>
        /// El puerto de la API para el icono de bandeja, que corre como usuario normal y ya no
        /// puede leer service.config.json (lleva secretos). El servicio lo publica en el registro.
        /// </summary>
        public static void PublishApiPort(int port)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(RegistryKey);
                key.SetValue("ApiPort", port, Microsoft.Win32.RegistryValueKind.DWord);
            }
            catch { /* el icono usará el puerto por defecto */ }
        }

        public static int ReadApiPort()
        {
            try
            {
                if (File.Exists(ConfigFile)) return Load().ApiPort;
            }
            catch (UnauthorizedAccessException) { }
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RegistryKey);
                if (key?.GetValue("ApiPort") is int port and > 0) return port;
            }
            catch { }
            return new ServiceConfig().ApiPort;
        }

        // ── Icono de bandeja ─────────────────────────────────────────────────

        /// <summary>Dónde se ve el icono de bandeja: "all" (consola, sesiones y puestos), "console" u "off".</summary>
        public string TrayIconMode => !TrayIcon ? "off" : TrayIconInSessions ? "all" : "console";

        /// <summary>
        /// Publica <see cref="TrayIconMode"/> en el registro: el icono corre como usuario normal y
        /// no puede leer service.config.json. Lo mira cada pocos segundos, así que el cambio es inmediato.
        /// </summary>
        public static void PublishTrayIcon(ServiceConfig cfg)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(RegistryKey);
                key.SetValue("TrayIcon", cfg.TrayIconMode, Microsoft.Win32.RegistryValueKind.String);
            }
            catch (Exception ex) { OpenStreamMS.Services.Logger.Warning($"[Config] No se pudo publicar el ajuste del icono de bandeja: {ex.Message}"); }
        }

        /// <summary>Lo que publicó el servicio; sin dato (versión anterior, registro ilegible), "all".</summary>
        public static string ReadTrayIconMode()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RegistryKey);
                if (key?.GetValue("TrayIcon") is string mode && mode is "all" or "console" or "off") return mode;
            }
            catch { }
            return "all";
        }

        /// <summary>¿Se ve el icono en esta sesión con este modo? (consola = el escritorio físico de este PC)</summary>
        public static bool TrayIconWanted(string mode, bool inConsole) =>
            mode switch { "off" => false, "console" => inConsole, _ => true };
    }
}
