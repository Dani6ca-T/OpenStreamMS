using System.Globalization;
using OpenStreamMS.Core.Api;
using OpenStreamMS.Services.Sunshine;

namespace OpenStreamMS.Services.StreamingHosts.Sunshine;

/// <summary>
/// Traduce una <see cref="StreamSession"/> al contexto del proveedor. Es la única pieza que
/// conoce los dos mundos: el paso 3 consiste en sustituir la construcción de <c>SunshineManager</c>
/// que hay en <c>StreamSessionService</c> por <c>provider.StartAsync(SunshineHostMapping.ToContext(...))</c>.
/// </summary>
public static class SunshineHostMapping
{
    public static StreamingHostProtocols ToProtocols(StreamProtocol protocol) => protocol switch
    {
        StreamProtocol.Moonlight => StreamingHostProtocols.Moonlight,
        StreamProtocol.WebRtc    => StreamingHostProtocols.WebRtc,
        _                        => StreamingHostProtocols.Both,
    };

    public static StreamingHostPortRequest ToPortRequest(StreamSession s) => new(
        s.SunshineStreamPort,
        ToProtocols(s.StreamProtocol),
        s.WebRtcPort,
        s.WebRtcMediaPortMin,
        s.WebRtcMediaPortMax);

    public static StreamingHostConfiguration ToConfiguration(StreamSession s) => new()
    {
        PublishedName = string.IsNullOrWhiteSpace(s.SunshineName) ? s.Name : s.SunshineName,
        Protocols = ToProtocols(s.StreamProtocol),
        BasePort = s.SunshineStreamPort,
        WebRtcPort = s.WebRtcPort,
        WebRtcMediaPortMin = s.WebRtcMediaPortMin,
        WebRtcMediaPortMax = s.WebRtcMediaPortMax,
        Options = ToOptions(s),
    };

    /// <summary>
    /// Opciones propias de Sunshine. El Core las guarda tal cual y las devuelve en el siguientearranque.
    /// <para>
    /// La captura efectiva (remoteidd solo con RemoteIdd activo en RDP-Tcp) la sigue decidiendo el
    /// servicio: aquí se pasa lo que la sesión tiene configurado.
    /// </para>
    /// </summary>
    public static Dictionary<string, string?> ToOptions(StreamSession s) => new()
    {
        [SunshineHostProvider.OptionCapture] = s.Capture,
        [SunshineHostProvider.OptionEncoder] = s.Encoder,
        [SunshineHostProvider.OptionOutputName] = s.OutputName,
        [SunshineHostProvider.OptionOriginWebUiAllowed] = s.OriginWebUiAllowed,
        [SunshineHostProvider.OptionGamepad] = s.GamepadType,
        [SunshineHostProvider.OptionVirtualDisplay] = s.VddEnabled ? "true" : "false",
        // Nunca por encima de info: GamepadSessionIsolation lee esas líneas del log de Sunshine.
        [SunshineHostProvider.OptionLogLevel] =
            SunshineConfigurator.ToSunshineLogLevel(Logger.Threshold).ToString(CultureInfo.InvariantCulture),
        [SunshineHostProvider.OptionAuthUser] = s.SunshineAuthUser,
        [SunshineHostProvider.OptionAuthPass] = s.SunshineAuthPass,
    };

    /// <summary>
    /// Contexto completo de arranque. <paramref name="windowsSessionId"/> es la sesión RDP donde debe
    /// correr el host; 0 la deja en la de consola, igual que hace hoy <c>EnsureRunning</c>.
    /// </summary>
    public static StreamingHostInstanceContext ToContext(
        StreamSession s, string sunshineExePath, string instanceDir, string stateDir, uint windowsSessionId = 0) =>
        new()
        {
            SessionId = s.Id,
            SessionName = s.Name,
            WindowsSessionId = windowsSessionId,
            RunAsUser = s.Username,
            RunAsDomain = s.Domain,
            RunAsSystem = StreamSessionService.CapturesWithRemoteIdd(s),
            HostExecutablePath = sunshineExePath,
            InstanceDirectory = instanceDir,
            StateDirectory = stateDir,
            Ports = ToPortRequest(s),
            Configuration = ToConfiguration(s),
        };
}
