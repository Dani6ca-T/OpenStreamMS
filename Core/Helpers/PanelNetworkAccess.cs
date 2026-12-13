using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace OpenStreamMS.Core.Helpers;

/// <summary>
/// Desde dónde se puede abrir el panel web y la API (Ajustes → Red): solo este PC, este PC y las
/// redes locales, o cualquier red. Decide en qué dirección escucha el servicio, qué conexiones
/// atiende y la regla del firewall de Windows que abre su puerto.
/// </summary>
public static class PanelNetworkAccess
{
    /// <summary>Solo este PC: escucha en 127.0.0.1 y no abre el puerto en el firewall.</summary>
    public const string ThisPc = "local";
    /// <summary>Este PC y las redes locales (privadas, el segmento de cada tarjeta, Tailscale). Por defecto.</summary>
    public const string LocalNetworks = "lan";
    /// <summary>Cualquier red, también internet si el router reenvía el puerto.</summary>
    public const string AnyNetwork = "any";

    public const string Default = LocalNetworks;
    public static readonly string[] Modes = [ThisPc, LocalNetworks, AnyNetwork];

    /// <summary>Regla del firewall que abre el puerto del panel (la misma que en versiones anteriores).</summary>
    public const string FirewallRuleName = "OpenStreamMS - Web API";

    /// <summary>
    /// Rangos que no salen a internet: privados, enlace local y 100.64.0.0/10 (el de Tailscale,
    /// que tampoco se enruta por internet). Los mismos que mira <see cref="IsLocalRange"/>.
    /// </summary>
    const string LocalRanges = "10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,169.254.0.0/16,100.64.0.0/10";

    /// <summary>El modo, o null si el valor no es uno de <see cref="Modes"/>.</summary>
    public static string? Parse(string? value) =>
        value?.Trim().ToLowerInvariant() is { } v && Array.IndexOf(Modes, v) >= 0 ? v : null;

    /// <summary>El modo guardado, o el de por defecto si falta o no es válido.</summary>
    public static string Normalize(string? value) => Parse(value) ?? Default;

    /// <summary>Dirección de escucha: solo loopback con <see cref="ThisPc"/>; si no, todas las IPv4.</summary>
    public static string ListenUrl(string? mode, int port) =>
        Normalize(mode) == ThisPc ? $"http://127.0.0.1:{port}" : $"http://0.0.0.0:{port}";

    /// <summary>
    /// ¿Se atiende una conexión desde esta dirección? Este PC siempre: la bandeja, el HUD, los
    /// puestos y las sesiones también llegan por loopback. Sin dirección (pruebas en memoria) cuenta
    /// como este PC. <paramref name="onLink"/> sustituye la consulta de las tarjetas en las pruebas.
    /// </summary>
    public static bool Allows(string? mode, IPAddress? remote, Func<IPAddress, bool>? onLink = null)
    {
        if (remote is null) return true;
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        if (IPAddress.IsLoopback(remote)) return true;
        return Normalize(mode) switch
        {
            AnyNetwork    => true,
            LocalNetworks => IsLocalRange(remote) || (onLink ?? IsOnLink)(remote),
            _             => false,
        };
    }

    /// <summary>Modos en los que esta dirección seguiría pudiendo abrir el panel.</summary>
    public static List<string> ModesAllowing(IPAddress? remote, Func<IPAddress, bool>? onLink = null) =>
        Modes.Where(m => Allows(m, remote, onLink)).ToList();

    /// <summary>Direcciones privadas, de enlace local o de 100.64.0.0/10 (Tailscale).</summary>
    public static bool IsLocalRange(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (a.AddressFamily == AddressFamily.InterNetworkV6)
            return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6UniqueLocal;
        if (a.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = a.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && (b[1] & 0xF0) == 16)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && (b[1] & 0xC0) == 64);
    }

    /// <summary>¿Está en el segmento de alguna tarjeta de este PC? Cubre redes locales con direcciones públicas.</summary>
    public static bool IsOnLink(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        var bytes = a.GetAddressBytes();
        foreach (var (net, prefix) in LocalSubnets())
            if (net.Length == bytes.Length && SamePrefix(net, bytes, prefix)) return true;
        return false;
    }

    /// <summary>¿Coinciden los primeros <paramref name="prefix"/> bits?</summary>
    public static bool SamePrefix(byte[] x, byte[] y, int prefix)
    {
        if (x.Length != y.Length || prefix < 0 || prefix > x.Length * 8) return false;
        int full = prefix / 8, rest = prefix % 8;
        for (int i = 0; i < full; i++) if (x[i] != y[i]) return false;
        if (rest == 0) return true;
        int mask = 0xFF << (8 - rest) & 0xFF;
        return (x[full] & mask) == (y[full] & mask);
    }

    static readonly object SubnetsLock = new();
    static (DateTime At, List<(byte[] Net, int Prefix)> Nets)? _subnets;

    /// <summary>Dirección y prefijo de cada tarjeta encendida; se vuelve a leer cada 30 s como mucho.</summary>
    static List<(byte[] Net, int Prefix)> LocalSubnets()
    {
        lock (SubnetsLock)
        {
            if (_subnets is { } cached && DateTime.UtcNow - cached.At < TimeSpan.FromSeconds(30)) return cached.Nets;
            var nets = new List<(byte[], int)>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;
                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        // Un prefijo muy corto haría "local" medio internet: solo segmentos de verdad.
                        int min = ua.Address.AddressFamily == AddressFamily.InterNetwork ? 8 : 32;
                        if (ua.PrefixLength >= min) nets.Add((ua.Address.GetAddressBytes(), ua.PrefixLength));
                    }
                }
            }
            catch { /* sin tarjetas: solo cuentan los rangos locales */ }
            _subnets = (DateTime.UtcNow, nets);
            return nets;
        }
    }

    static readonly ConcurrentDictionary<IPAddress, DateTime> LastRejected = new();

    /// <summary>true la primera vez en una hora que se rechaza esta dirección: para no llenar el log.</summary>
    public static bool FirstRejectionInAWhile(IPAddress? remote)
    {
        if (remote is null) return false;
        var now = DateTime.UtcNow;
        if (LastRejected.TryGetValue(remote, out var last) && now - last < TimeSpan.FromHours(1)) return false;
        if (LastRejected.Count > 1000) LastRejected.Clear();
        LastRejected[remote] = now;
        return true;
    }

    /// <summary>
    /// Argumentos de netsh para crear la regla, de mejor a peor (el primero que funcione vale).
    /// Vacío con <see cref="ThisPc"/>: no se abre nada. Con redes locales, en todos los perfiles pero
    /// solo desde direcciones locales: muchas redes de casa están marcadas como públicas en Windows y
    /// limitarlo a las privadas dejaba fuera al móvil del mismo wifi. "localsubnet" añade el segmento
    /// de cada tarjeta; por si netsh no lo admite en lista, hay una segunda forma solo con los rangos.
    /// Con cualquier red, en todos los perfiles y desde cualquier dirección.
    /// </summary>
    public static string[] FirewallAddArgs(string? mode, int port)
    {
        var add = $"advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow protocol=TCP localport={port}";
        return Normalize(mode) switch
        {
            LocalNetworks => [$"{add} profile=any remoteip=localsubnet,{LocalRanges}",
                              $"{add} profile=any remoteip={LocalRanges}"],
            AnyNetwork    => [$"{add} profile=any"],
            _             => [],
        };
    }

    /// <summary>
    /// Deja la regla del firewall como pide el modo. Sustituye la de versiones anteriores, que
    /// abría el puerto en todos los perfiles y a cualquier origen. false si no se pudo crear.
    /// </summary>
    public static bool ApplyFirewallRule(string? mode, int port)
    {
        RemoveFirewallRule();
        var candidates = FirewallAddArgs(mode, port);
        return candidates.Length == 0 || candidates.Any(args => RunNetsh(args) == 0);
    }

    public static void RemoveFirewallRule() =>
        RunNetsh($"advfirewall firewall delete rule name=\"{FirewallRuleName}\"");

    static int RunNetsh(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh.exe", args)
            {
                UseShellExecute        = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true,
            };
            using var p = Process.Start(psi)!;
            // Leer la salida mientras corre: si nadie vacía la tubería y se llena, el proceso no termina.
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30_000)) { try { p.Kill(true); } catch { } return -1; }
            Task.WaitAll([stdout, stderr], 2_000);
            return p.ExitCode;
        }
        catch { return -1; }
    }
}

/// <summary>
/// Dirección de escucha del panel como configuración de Kestrel ("Kestrel:Endpoints:Panel:Url").
/// Al cambiarla, Kestrel cierra el punto de escucha viejo y abre el nuevo sin reiniciar el servicio.
/// </summary>
public sealed class PanelListenAddress : Microsoft.Extensions.Configuration.ConfigurationProvider,
                                         Microsoft.Extensions.Configuration.IConfigurationSource
{
    const string Key = "Kestrel:Endpoints:Panel:Url";

    public PanelListenAddress(string url) => Data[Key] = url;

    public string Url => Data[Key] ?? "";

    public Microsoft.Extensions.Configuration.IConfigurationProvider Build(
        Microsoft.Extensions.Configuration.IConfigurationBuilder builder) => this;

    public void Set(string url)
    {
        if (Url == url) return;
        Data[Key] = url;
        OnReload();
    }
}
