using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services.Seats;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace OpenStreamMS.Services.Gamepad;

/// <summary>
/// Mandos Xbox por Bluetooth (Xbox One S, Elite 2, Series X|S). Windows les pone el filtro
/// <c>xinputhid</c>, que se queda con su colección HID: la reescribe (entrada de 16 bytes, sin
/// informe de salida, sin informes para ReadFile) y publica en ella la interfaz XUSB de XInput, que
/// solo atiende a la sesión de consola: desde un puesto o una sesión de stream contesta
/// ERROR_DEVICE_NOT_CONNECTED (lo mismo que se vio con OsmsPad). Fuera de la consola, un lector en
/// la consola lo lee por XUSB y este servicio lo entrega a la sesión destino como un mando Xbox 360
/// de ViGEmBus (<see cref="XboxBluetoothBridge"/>), igual que <see cref="PadCapture"/> con los USB.
/// </summary>
internal static partial class XboxBluetooth
{
    public const ushort MicrosoftVendor = 0x045E;

    /// <summary>xinputhid está entre los filtros del nodo: XInput solo lo ve en la consola.</summary>
    public static bool HasXInputHid(IEnumerable<string> upperFilters) =>
        upperFilters.Any(f => f.Equals("xinputhid", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Nodo que lleva xinputhid de una colección HID de mando, o null. Con Bluetooth, xinputhid.inf
    /// lo pone en el servicio HID del aparato (<c>BTHENUM\{00001124…}</c> o
    /// <c>BTHLEDevice\{00001812…}</c>), no en la colección; por cable (GIP), en la propia colección.
    /// Aun así, la interfaz XUSB que abre XInput queda en la colección (visto por Bluetooth LE); el
    /// servicio también se oculta. Sube desde la colección solo por los nodos Bluetooth del aparato,
    /// nunca hasta la radio.
    /// </summary>
    internal static string? XInputHidNode(string collection, Func<string, string?> parentOf,
                                          Func<string, IEnumerable<string>> upperFilters)
    {
        bool first = true;
        for (string? id = collection; id is not null; id = parentOf(id), first = false)
        {
            if (!first && !IsBluetoothDeviceNode(id)) return null;
            if (HasXInputHid(upperFilters(id))) return id;
        }
        return null;
    }

    private static bool IsBluetoothDeviceNode(string id) =>
        id.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith(@"BTHLE\", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith(@"BTHLEDEVICE\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Fabricante y producto del id de una colección HID Bluetooth: <c>…_VID&amp;0002045E_PID&amp;0B05…</c>
    /// (clásico, con la fuente del id delante) o <c>…&amp;Dev&amp;VID_045E&amp;PID_0B13&amp;REV_0509&amp;dirección…</c>
    /// (LE: Windows reescribe el id de instancia; <c>_Dev_VID&amp;02045e_PID&amp;0b13</c> solo sale en los
    /// ids de hardware y en el servicio <c>BTHLEDevice\…</c>, que también valen).
    /// </summary>
    public static (ushort Vendor, ushort Product)? VendorProduct(string instanceId)
    {
        var m = VidPidRegex().Match(instanceId);
        if (!m.Success) return null;
        string vid = m.Groups[1].Value;
        return (Convert.ToUInt16(vid[^4..], 16), Convert.ToUInt16(m.Groups[2].Value, 16));
    }

    [GeneratedRegex(@"[_&]VID[&_]([0-9A-F]{4,8})[_&]PID[&_]([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex VidPidRegex();
}

/// <summary>
/// Entrega un mando Xbox Bluetooth a una sesión que no es la consola como mando X360 de ViGEmBus.
/// El físico está oculto a todas las sesiones (jail de HidHide sin sesión) y lo lee un
/// <c>--xbox-bt-relay</c> (<see cref="XboxBluetoothRelay"/>) que este puente lanza como SYSTEM en
/// la sesión de consola, la única que xinputhid atiende; puede abrirlo porque el ejecutable está en
/// la lista blanca de HidHide mientras hay puentes (ver GamepadSessionIsolation.SyncBridges). La
/// vibración que pide el juego vuelve por la misma tubería. Si el mando se apaga, se duerme o se
/// aleja, se borra el virtual y se vuelve a crear al volver; si cambia la sesión de consola, el
/// lector se relanza allí.
/// </summary>
internal sealed class XboxBluetoothBridge : IDisposable
{
    private const uint NoConsole = 0xFFFFFFFF;

    private readonly string _node;
    private readonly uint _session;
    private readonly string _owner;
    private readonly Thread _thread;
    private readonly ManualResetEvent _stop = new(false);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private volatile bool _stopping;
    private NamedPipeServerStream? _pipe;
    private int _relayPid;
    private ViGEmPads? _pads;
    private uint? _pad;
    private (byte Large, byte Small)? _rumble;

    public string Node => _node;
    public uint Session => _session;

    public XboxBluetoothBridge(string node, uint windowsSession, string owner)
    {
        _node = node;
        _session = windowsSession;
        _owner = owner;
        // Antes del mando virtual: sin esto nacería con el filtro de Steam (ver SteamXboxFilter).
        SteamXboxFilter.Engage(OwnerKey);
        _thread = new Thread(Run) { IsBackground = true, Name = $"Xbox BT {node}" };
        _thread.Start();
    }

    private string OwnerKey => $"bluetooth:{_node}:{_session}";

    private void Run()
    {
        string? lastProblem = null;
        while (!_stopping)
        {
            string? problem;
            try { problem = Serve(); }
            catch (Exception ex) { problem = _stopping ? null : ex.Message; }
            finally
            {
                DropPad();
                StopRelay();
            }
            if (_stopping) break;
            if (problem is not null && problem != lastProblem) Logger.Warning($"[Gamepad] {_node}: {problem}");
            lastProblem = problem;
            _stop.WaitOne(2000);
        }
    }

    /// <summary>
    /// Lanza el lector en la sesión de consola y atiende su tubería hasta que se cierra o cambia la
    /// consola. Devuelve el motivo si no se pudo (null si no hay nada que contar).
    /// </summary>
    private string? Serve()
    {
        uint console = WTSGetActiveConsoleSessionId();
        // Cambio de usuario en curso, o la consola es ya la sesión destino: el aislamiento quita
        // este puente en su próxima pasada.
        if (console == NoConsole || console == _session) return null;
        var exe = Environment.ProcessPath;
        if (exe is null || !File.Exists(exe)) return "no se encuentra el ejecutable del servicio";
        if (_pads is null)
        {
            _pads = ViGEmPads.Open();
            if (_pads is null) return "ViGEmBus no responde";
            _pads.Feedback += OnFeedback;
        }

        string name = $"OpenStreamMS.XboxBt.{Guid.NewGuid():N}";
        using var pipe = SeatPipes.CreateServer(name, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        int pid = new ProcessInSession().LaunchInSession(console, exe, $"--xbox-bt-relay {name} \"{_node}\"",
                                                         priorityClass: ProcessInSession.ABOVE_NORMAL_PRIORITY_CLASS,
                                                         asSystem: true);
        lock (_lock) _relayPid = pid;
        using (var accept = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
        {
            accept.CancelAfter(TimeSpan.FromSeconds(15));
            try { SeatPipes.AcceptFrom(pipe, p => p == pid, "lector Xbox Bluetooth", accept.Token); }
            catch (OperationCanceledException) when (!_stopping) { return $"el lector de la consola (proceso {pid}) no se conectó"; }
        }
        lock (_lock) _pipe = pipe;
        Logger.Log($"[Gamepad] {_owner}: {_node} se lee en la sesión de consola {console} (proceso {pid}) " +
                   $"y va a la sesión {_session} como mando Xbox 360 virtual (XInput no atiende un Xbox Bluetooth fuera de la consola).");
        try { return ReadLoop(pipe, console); }
        finally { lock (_lock) _pipe = null; }
    }

    private string? ReadLoop(NamedPipeServerStream pipe, uint console)
    {
        var frame = new byte[XboxBluetoothWire.StateSize];
        int sent = 0;
        while (!_stopping)
        {
            var read = ReadFrameAsync(pipe, frame, _cts.Token);
            // Sin Task.Wait, que envuelve los errores en AggregateException: GetResult da el de verdad.
            while (!((IAsyncResult)read).AsyncWaitHandle.WaitOne(1000))
            {
                if (_stopping) return null;
                uint now = WTSGetActiveConsoleSessionId();
                if (now != console && now != NoConsole)
                {
                    Logger.Log($"[Gamepad] La sesión de consola pasa de {console} a {now}: el lector de {_node} se relanza allí.");
                    return null;
                }
            }
            if (!read.GetAwaiter().GetResult()) return _stopping ? null : "el lector de la consola se cerró";

            if (XboxBluetoothWire.ReadState(frame) is not { } state)
            {
                if (_pad is null) continue;
                DropPad();
                Logger.Log($"[Gamepad] {_node} apagado, dormido o fuera de alcance; se espera a que vuelva.");
                continue;
            }
            if (_pad is not { } pad)
            {
                pad = _pads!.Create(_session, _owner);
                lock (_lock) { _pad = pad; _rumble = null; }
                Logger.Log($"[Gamepad] {_owner}: {_node} → mando virtual ViGEm X360 #{pad} en la sesión {_session}.");
            }
            _pads!.Input(pad, state);
            if (++sent is 1 or 500)
                Logger.Log($"[Gamepad] {sent} estado(s) entregados al mando virtual de {_node} " +
                           $"(botones 0x{state.Buttons:X4}, LX {state.ThumbLX}, LY {state.ThumbLY}).");
        }
        return null;
    }

    private static async Task<bool> ReadFrameAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private void OnFeedback(uint pad, byte large, byte small, byte led)
    {
        lock (_lock)
        {
            if (_pad != pad || _pipe is null || _rumble == (large, small)) return;
            _rumble = (large, small);
            try { _pipe.Write(XboxBluetoothWire.Rumble(large, small)); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    private void DropPad()
    {
        uint? pad;
        lock (_lock) { pad = _pad; _pad = null; _rumble = null; }
        if (pad is { } p) _pads?.Destroy(p);
    }

    /// <summary>
    /// Para el lector. Al cerrar la tubería sale solo y deja de vibrar el mando; si no, se le mata.
    /// </summary>
    private void StopRelay()
    {
        int pid;
        lock (_lock) { pid = _relayPid; _relayPid = 0; }
        if (pid == 0) return;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.WaitForExit(1000)) p.Kill();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        _stopping = true;
        _stop.Set();
        _cts.Cancel();
        NamedPipeServerStream? pipe;
        lock (_lock) pipe = _pipe;
        try { pipe?.Dispose(); } catch (IOException) { }
        _thread.Join(3000);
        DropPad();
        StopRelay();
        if (_pads is not null)
        {
            _pads.Feedback -= OnFeedback;
            try { _pads.Dispose(); } catch { }
        }
        SteamXboxFilter.Release(OwnerKey);
        _cts.Dispose();
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
}
