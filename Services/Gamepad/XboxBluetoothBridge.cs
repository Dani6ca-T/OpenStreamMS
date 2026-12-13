using Microsoft.Win32.SafeHandles;
using OpenStreamMS.Core.Helpers;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace OpenStreamMS.Services.Gamepad;

/// <summary>
/// Mandos Xbox por Bluetooth (Xbox One S, Elite 2, Series X|S). XInput los lee por
/// <c>xinputhid</c>, el filtro que Windows pone sobre su colección HID, y <c>xinputhid</c> solo
/// atiende a la sesión de consola: desde un puesto o una sesión de stream contesta
/// ERROR_DEVICE_NOT_CONNECTED, aunque el dispositivo se abra (lo mismo que se vio con OsmsPad).
/// Fuera de la consola, este servicio lee su colección HID y lo entrega a la sesión destino como
/// un mando Xbox 360 de ViGEmBus (<see cref="XboxBluetoothBridge"/>), igual que
/// <see cref="PadCapture"/> con los mandos USB.
/// </summary>
internal static partial class XboxBluetooth
{
    public const ushort MicrosoftVendor = 0x045E;

    /// <summary>Xbox Series X|S por Bluetooth LE: trae el botón Compartir, aparte del Back.</summary>
    public const ushort SeriesBle = 0x0B13;

    /// <summary>xinputhid está entre los filtros del nodo: XInput solo lo ve en la consola.</summary>
    public static bool HasXInputHid(IEnumerable<string> upperFilters) =>
        upperFilters.Any(f => f.Equals("xinputhid", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Nodo que lleva xinputhid de una colección HID de mando, o null. Con Bluetooth, xinputhid.inf
    /// lo pone en el servicio HID del aparato (<c>BTHENUM\{00001124…}</c> o
    /// <c>BTHLEDevice\{00001812…}</c>), no en la colección; por cable (GIP), en la propia colección.
    /// XInput abre ese nodo: es el que hay que ocultar para que la consola deje de leer el mando.
    /// Sube desde la colección solo por los nodos Bluetooth del aparato, nunca hasta la radio.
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
/// Traduce los informes HID de un mando Xbox por Bluetooth a estado XInput. Formatos tomados del
/// driver HIDAPI de SDL (<c>SDL_hidapi_xboxone.c</c>, zlib). <paramref name="data"/>[0] es el id
/// del informe y la longitud es la que da Windows: la del informe de entrada más largo de la
/// colección, con la que SDL distingue las versiones de firmware.
/// <list type="bullet">
/// <item>0x01 de 16 bytes: Xbox One S con firmware 3.x (Guide en un informe 0x02 aparte).</item>
/// <item>0x01 de más de 16: firmware 4.8 o posterior, Elite 2 y Series (Back y Guide en el byte 15).</item>
/// <item>0x02: botón Guide, en los firmwares que lo mandan aparte.</item>
/// </list>
/// </summary>
internal sealed class XboxBluetoothReport(ushort productId)
{
    // Botones de XINPUT_GAMEPAD
    private const ushort DpadUp = 0x0001, DpadDown = 0x0002, DpadLeft = 0x0004, DpadRight = 0x0008;
    private const ushort Start = 0x0010, Back = 0x0020, LeftThumb = 0x0040, RightThumb = 0x0080;
    private const ushort LeftShoulder = 0x0100, RightShoulder = 0x0200, Guide = 0x0400;
    private const ushort A = 0x1000, B = 0x2000, X = 0x4000, Y = 0x8000;

    private readonly bool _shareButton = productId == XboxBluetooth.SeriesBle;
    /// <summary>El mando manda el Guide en su propio informe (0x02): el bit del byte 15 no cuenta.</summary>
    private bool _guidePacket;
    private bool _guide;
    private PadState _state;

    public PadState State => _state;

    /// <summary>Aplica un informe leído. True si cambió el estado.</summary>
    public bool Apply(ReadOnlySpan<byte> data)
    {
        var before = _state;
        switch (data.Length > 0 ? data[0] : -1)
        {
            case 0x01 when data.Length >= 16:
                _state = ParseState(data);
                break;
            case 0x02 when data.Length >= 2:
                _guidePacket = true;
                _guide = (data[1] & 0x01) != 0;
                _state = _state with { Buttons = (ushort)(_guide ? _state.Buttons | Guide : _state.Buttons & ~Guide) };
                break;
            default:
                return false;   // batería (0x04) u otros
        }
        return _state != before;
    }

    private PadState ParseState(ReadOnlySpan<byte> d)
    {
        ushort buttons = d[13] switch
        {
            1 => DpadUp,
            2 => DpadUp | DpadRight,
            3 => DpadRight,
            4 => DpadRight | DpadDown,
            5 => DpadDown,
            6 => DpadDown | DpadLeft,
            7 => DpadLeft,
            8 => DpadLeft | DpadUp,
            _ => 0,
        };
        void Set(bool pressed, ushort bit) { if (pressed) buttons |= bit; }

        if (d.Length == 16)
        {
            Set((d[14] & 0x01) != 0, A);
            Set((d[14] & 0x02) != 0, B);
            Set((d[14] & 0x04) != 0, X);
            Set((d[14] & 0x08) != 0, Y);
            Set((d[14] & 0x10) != 0, LeftShoulder);
            Set((d[14] & 0x20) != 0, RightShoulder);
            Set((d[14] & 0x40) != 0, Back);
            Set((d[14] & 0x80) != 0, Start);
            Set((d[15] & 0x01) != 0, LeftThumb);
            Set((d[15] & 0x02) != 0, RightThumb);
            Set(_guide, Guide);
        }
        else
        {
            Set((d[14] & 0x01) != 0, A);
            Set((d[14] & 0x02) != 0, B);
            Set((d[14] & 0x08) != 0, X);
            Set((d[14] & 0x10) != 0, Y);
            Set((d[14] & 0x40) != 0, LeftShoulder);
            Set((d[14] & 0x80) != 0, RightShoulder);
            Set((d[15] & 0x08) != 0, Start);
            Set((d[15] & 0x20) != 0, LeftThumb);
            Set((d[15] & 0x40) != 0, RightThumb);
            Set(_guidePacket ? _guide : (d[15] & 0x10) != 0, Guide);
            // Sin Compartir, algunos firmwares mandan el Back en el byte 16.
            Set((d[15] & 0x04) != 0 || (!_shareButton && (d[16] & 0x01) != 0), Back);
        }

        return new PadState(
            Buttons: buttons,
            LeftTrigger: Trigger(d[9], d[10]),
            RightTrigger: Trigger(d[11], d[12]),
            ThumbLX: AxisX(d[1], d[2]),
            ThumbLY: AxisY(d[3], d[4]),
            ThumbRX: AxisX(d[5], d[6]),
            ThumbRY: AxisY(d[7], d[8]));
    }

    /// <summary>Gatillo de 10 bits (0-1023) a 0-255.</summary>
    private static byte Trigger(byte lo, byte hi) => (byte)Math.Min(255, (lo | (hi << 8)) >> 2);

    /// <summary>Eje de 16 bits sin signo, centro 0x8000, a XInput (derecha positiva).</summary>
    private static short AxisX(byte lo, byte hi) => (short)((lo | (hi << 8)) - 0x8000);

    /// <summary>Igual, pero HID da arriba = 0 y XInput arriba = positivo (centro en 0).</summary>
    private static short AxisY(byte lo, byte hi) => (short)Math.Clamp(0x8000 - (lo | (hi << 8)), short.MinValue, short.MaxValue);

    /// <summary>
    /// Informe de vibración (0x03): motores grande y pequeño de 0-255 a 0-100 %, sin los de los
    /// gatillos; duración y repetición como SDL.
    /// </summary>
    public static byte[] Rumble(byte large, byte small) =>
        [0x03, 0x0F, 0x00, 0x00, (byte)(large * 100 / 255), (byte)(small * 100 / 255), 0xFF, 0x00, 0xEB];
}

/// <summary>
/// Lee la colección HID de un mando Xbox Bluetooth y lo reproduce en un mando X360 de ViGEmBus
/// en la sesión destino; la vibración que pide el juego vuelve al mando. El físico está oculto a
/// todas las sesiones (jail de HidHide sin sesión) y este servicio lo abre por estar en la lista
/// blanca de HidHide mientras haya algún puente (ver GamepadSessionIsolation.SyncBridges).
/// Si el mando se apaga, se duerme o se aleja, se borra el virtual y se vuelve a crear al volver.
/// </summary>
internal sealed unsafe class XboxBluetoothBridge : IDisposable
{
    private static readonly Guid HidInterface = new("4d1e55b2-f16f-11cf-88cb-001111000030");

    private readonly string _node;
    private readonly uint _session;
    private readonly string _owner;
    private readonly Thread _thread;
    private readonly ManualResetEvent _stop = new(false);
    private readonly object _lock = new();
    private volatile bool _stopping;
    private SafeFileHandle? _file;
    private int _outputLength;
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
        _thread = new Thread(Run) { IsBackground = true, Name = $"Xbox BT {node}", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private string OwnerKey => $"bluetooth:{_node}:{_session}";

    private void Run()
    {
        string? lastError = null;
        while (!_stopping)
        {
            try
            {
                if (Open(out int inputLength, out ushort product) is { } error)
                {
                    if (error != lastError) Logger.Log($"[Gamepad] Esperando a {_node}: {error}");
                    lastError = error;
                    Close();
                    if (_stop.WaitOne(1000)) break;
                    continue;
                }
                lastError = null;

                if (_pads is null)
                {
                    _pads = ViGEmPads.Open();
                    if (_pads is null) { _stop.WaitOne(5000); continue; }
                    _pads.Feedback += OnFeedback;
                }
                var parser = new XboxBluetoothReport(product);
                var pad = _pads.Create(_session, _owner);
                lock (_lock) { _pad = pad; _rumble = null; }
                _pads.Input(pad, parser.State);   // en reposo hasta el primer informe
                Logger.Log($"[Gamepad] {_owner}: {_node} → mando virtual ViGEm X360 #{pad} en la sesión {_session} " +
                           "(XInput no atiende un Xbox Bluetooth fuera de la consola).");

                string? why = ReadLoop(inputLength, parser, pad);
                if (!_stopping)
                    Logger.Log($"[Gamepad] {_node} apagado, dormido o fuera de alcance ({why ?? "fin de la lectura"}); se espera a que vuelva.");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Gamepad] {_node}: {ex.Message}");
                _stop.WaitOne(1000);
            }
            finally
            {
                DropPad();
                Close();
            }
        }
    }

    /// <summary>Lee informes hasta que el mando se va o se para el puente. Devuelve el motivo del fin.</summary>
    private string? ReadLoop(int inputLength, XboxBluetoothReport parser, uint pad)
    {
        var file = _file!;
        var buffer = new byte[inputLength];
        var ov = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
        using var done = new ManualResetEvent(false);
        ov->EventHandle = done.SafeWaitHandle.DangerousGetHandle();
        int traced = 0, sent = 0;
        try
        {
            fixed (byte* p = buffer)
                while (!_stopping)
                {
                    done.Reset();
                    if (!ReadFile(file, p, buffer.Length, IntPtr.Zero, ov))
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error != ErrorIoPending) return $"ReadFile {error}";
                        if (WaitHandle.WaitAny([done, _stop]) == 1)
                        {
                            CancelIoEx(file, ov);
                            GetOverlappedResult(file, ov, out _, true);
                            return null;
                        }
                    }
                    if (!GetOverlappedResult(file, ov, out int read, false)) return $"lectura {Marshal.GetLastWin32Error()}";

                    // Los primeros informes en crudo: no hay muchos mandos de prueba y los formatos
                    // cambian con el firmware.
                    if (traced < 6) { traced++; Logger.Log($"[Gamepad] {_node}: informe ({read} bytes): {Convert.ToHexString(buffer, 0, Math.Min(read, 40))}"); }
                    if (!parser.Apply(buffer.AsSpan(0, read))) continue;
                    _pads!.Input(pad, parser.State);
                    if (++sent is 1 or 50 or 500)
                        Logger.Log($"[Gamepad] {sent} estado(s) entregados al mando virtual de {_node} (botones 0x{parser.State.Buttons:X4}, LX {parser.State.ThumbLX}, LY {parser.State.ThumbLY}).");
                }
            return null;
        }
        finally
        {
            NativeMemory.Free(ov);
        }
    }

    /// <summary>Abre la colección HID; null si está lista o el motivo por el que no.</summary>
    private string? Open(out int inputLength, out ushort product)
    {
        inputLength = 0;
        product = 0;
        var g = HidInterface;
        if (CM_Get_Device_Interface_List_SizeW(out int len, ref g, _node, 0) != 0 || len <= 1) return "sin interfaz HID (apagado o fuera de alcance)";
        var list = new char[len];
        if (CM_Get_Device_Interface_ListW(ref g, _node, list, len, 0) != 0) return "sin interfaz HID";
        string path = new string(list).Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (path.Length == 0) return "sin interfaz HID";

        var file = CreateFileW(path, GenericRead | GenericWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
        if (file.IsInvalid)
        {
            int e = Marshal.GetLastWin32Error();
            file.Dispose();
            return e == 5 ? "acceso denegado (¿el servicio no está en la lista blanca de HidHide?)" : $"CreateFile {e}";
        }
        var attributes = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
        if (HidD_GetAttributes(file, ref attributes)) product = attributes.ProductID;
        if (!HidD_GetPreparsedData(file, out var preparsed)) { file.Dispose(); return "sin descriptor HID"; }
        try
        {
            if (HidP_GetCaps(preparsed, out var caps) != HidpStatusSuccess) { file.Dispose(); return "sin capacidades HID"; }
            inputLength = caps.InputReportByteLength;
            lock (_lock) { _file = file; _outputLength = caps.OutputReportByteLength; }
        }
        finally { HidD_FreePreparsedData(preparsed); }
        return inputLength < 16 ? $"informe de entrada de {inputLength} bytes: no es un mando Xbox" : null;
    }

    private void OnFeedback(uint pad, byte large, byte small, byte led)
    {
        lock (_lock)
        {
            if (_pad != pad || _file is null || _rumble == (large, small)) return;
            _rumble = (large, small);
            Write(XboxBluetoothReport.Rumble(large, small));
        }
    }

    /// <summary>Manda un informe de salida (con <see cref="_lock"/> tomado). Espera como mucho 200 ms.</summary>
    private void Write(byte[] report)
    {
        if (_file is null || _outputLength < report.Length) return;
        var buffer = new byte[_outputLength];
        report.CopyTo(buffer, 0);
        var ov = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
        using var done = new ManualResetEvent(false);
        ov->EventHandle = done.SafeWaitHandle.DangerousGetHandle();
        try
        {
            fixed (byte* p = buffer)
            {
                if (!WriteFile(_file, p, buffer.Length, IntPtr.Zero, ov))
                {
                    if (Marshal.GetLastWin32Error() != ErrorIoPending) return;   // no llegó a empezar
                    if (!done.WaitOne(200)) CancelIoEx(_file, ov);
                }
                GetOverlappedResult(_file, ov, out _, true);
            }
        }
        finally { NativeMemory.Free(ov); }
    }

    private void DropPad()
    {
        uint? pad;
        lock (_lock) { pad = _pad; _pad = null; }
        if (pad is { } p) _pads?.Destroy(p);
    }

    private void Close()
    {
        lock (_lock)
        {
            _file?.Dispose();
            _file = null;
            _outputLength = 0;
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _stop.Set();
        _thread.Join(3000);
        DropPad();
        Close();
        if (_pads is not null)
        {
            _pads.Feedback -= OnFeedback;
            try { _pads.Dispose(); } catch { }
        }
        SteamXboxFilter.Release(OwnerKey);
    }

    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint FileShareReadWrite = 0x3, OpenExisting = 3, FileFlagOverlapped = 0x40000000;
    private const int ErrorIoPending = 997;
    private const int HidpStatusSuccess = 0x00110000;

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public int Size;
        public ushort VendorID, ProductID, VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        public fixed ushort Reserved[17];
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
                      NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
                      NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle file, byte* buffer, int length, IntPtr read, NativeOverlapped* overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle file, byte* buffer, int length, IntPtr written, NativeOverlapped* overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(SafeFileHandle file, NativeOverlapped* overlapped, out int transferred, bool wait);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle file, NativeOverlapped* overlapped);
    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetAttributes(SafeFileHandle file, ref HIDD_ATTRIBUTES attributes);
    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle file, out IntPtr preparsed);
    [DllImport("hid.dll")]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsed);
    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsed, out HIDP_CAPS caps);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_SizeW(out int len, ref Guid g, string device, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(ref Guid g, string device, char[] buffer, int len, int flags);
}
