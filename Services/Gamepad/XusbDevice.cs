using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace OpenStreamMS.Services.Gamepad;

/// <summary>
/// Interfaz XUSB de un mando: la que usa xinput1_4 por dentro, con IOCTL sin documentar. xinputhid
/// la publica en la colección HID de los mandos Xbox Bluetooth y solo la atiende desde la sesión de
/// consola (ver <see cref="XboxBluetoothRelay"/>). Formato medido el 2026-12-13 con un Series X|S
/// por Bluetooth LE en Windows 11 26300 (XUSB 0x0103), comparado con XInputGetState:
/// <list type="bullet">
/// <item>GET_INFORMATION (12 bytes): versión, …, fabricante y producto en los bytes 8 y 10.</item>
/// <item>GET_STATE, entrada <c>{0x01, 0x01, índice}</c>; salida de 29 bytes: versión, estado (1 =
/// conectado) en el 2, número de paquete en el 5 y, desde el 11, XINPUT_GAMEPAD tal cual.</item>
/// <item>SET_STATE: <c>{índice, 0, motor grande, motor pequeño, 2}</c>, motores de 0-255 (los
/// 16 bits de XInputSetState sin el byte bajo).</item>
/// </list>
/// </summary>
internal sealed class XusbDevice : IDisposable
{
    public static readonly Guid Interface = new("EC87F1E3-C13B-4100-B5F7-8B84D54260CB");

    private const uint IoctlGetInformation = 0x80006000;
    private const uint IoctlGetState = 0x8000E00C;
    private const uint IoctlSetState = 0x8000A010;
    /// <summary>Versión desde la que GET_STATE lleva la versión delante (entrada y salida).</summary>
    internal const ushort VersionWithHeader = 0x0101;
    internal const int StateLength = 29;
    private const int ErrorDeviceNotConnected = 1167;

    private readonly SafeFileHandle _file;
    private readonly byte[] _request;

    public ushort Version { get; }
    public ushort Vendor { get; }
    public ushort Product { get; }

    private XusbDevice(SafeFileHandle file, ushort version, ushort vendor, ushort product)
    {
        _file = file;
        Version = version;
        Vendor = vendor;
        Product = product;
        _request = StateRequest(0);
    }

    /// <summary>
    /// Abre la interfaz XUSB de <paramref name="device"/> (la colección HID del mando). Devuelve null
    /// y el motivo si no está o no se puede usar.
    /// </summary>
    public static XusbDevice? Open(string device, out string? error)
    {
        error = null;
        var g = Interface;
        if (CM_Get_Device_Interface_List_SizeW(out int len, ref g, device, 0) != 0 || len <= 1)
        {
            error = "sin interfaz XInput (apagado o fuera de alcance)";
            return null;
        }
        var list = new char[len];
        if (CM_Get_Device_Interface_ListW(ref g, device, list, len, 0) != 0) { error = "sin interfaz XInput"; return null; }
        string path = new string(list).Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (path.Length == 0) { error = "sin interfaz XInput"; return null; }

        var file = CreateFileW(path, GenericRead | GenericWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (file.IsInvalid)
        {
            int e = Marshal.GetLastWin32Error();
            file.Dispose();
            error = e == 5 ? "acceso denegado (¿el servicio no está en la lista blanca de HidHide?)" : $"CreateFile {e}";
            return null;
        }
        var info = new byte[12];
        if (!DeviceIoControl(file, IoctlGetInformation, null, 0, info, info.Length, out int got, IntPtr.Zero) ||
            ParseInformation(info.AsSpan(0, got)) is not { } parsed)
        {
            int e = Marshal.GetLastWin32Error();
            file.Dispose();
            error = $"GET_INFORMATION {e}";
            return null;
        }
        if (parsed.Version < VersionWithHeader)
        {
            file.Dispose();
            error = $"versión XUSB 0x{parsed.Version:X4} sin soporte";
            return null;
        }
        return new XusbDevice(file, parsed.Version, parsed.Vendor, parsed.Product);
    }

    /// <summary>
    /// Lee el estado. False si el mando ya no está (o xinputhid no atiende a esta sesión);
    /// <paramref name="error"/> es el código de Windows.
    /// </summary>
    public bool TryGetState(out XusbState state, out int error)
    {
        state = default;
        var buffer = new byte[StateLength];
        if (!DeviceIoControl(_file, IoctlGetState, _request, _request.Length, buffer, buffer.Length, out int got, IntPtr.Zero))
        {
            error = Marshal.GetLastWin32Error();
            return false;
        }
        if (ParseState(buffer.AsSpan(0, got)) is not { Connected: true } s)
        {
            error = ErrorDeviceNotConnected;
            return false;
        }
        error = 0;
        state = s;
        return true;
    }

    /// <summary>Vibración: motores grande y pequeño de 0-255.</summary>
    public bool SetRumble(byte large, byte small)
    {
        var request = RumbleRequest(large, small);
        return DeviceIoControl(_file, IoctlSetState, request, request.Length, null, 0, out _, IntPtr.Zero);
    }

    public void Dispose() => _file.Dispose();

    // ── Formato (sin E/S, para los tests) ────────────────────────────────────

    internal static (ushort Version, ushort Vendor, ushort Product)? ParseInformation(ReadOnlySpan<byte> d) =>
        d.Length < 12 ? null
        : (BinaryPrimitives.ReadUInt16LittleEndian(d), BinaryPrimitives.ReadUInt16LittleEndian(d[8..]),
           BinaryPrimitives.ReadUInt16LittleEndian(d[10..]));

    internal static byte[] StateRequest(byte index) => [0x01, 0x01, index];

    internal static XusbState? ParseState(ReadOnlySpan<byte> d)
    {
        if (d.Length < 23) return null;
        var pad = new PadState(
            Buttons: BinaryPrimitives.ReadUInt16LittleEndian(d[11..]),
            LeftTrigger: d[13],
            RightTrigger: d[14],
            ThumbLX: BinaryPrimitives.ReadInt16LittleEndian(d[15..]),
            ThumbLY: BinaryPrimitives.ReadInt16LittleEndian(d[17..]),
            ThumbRX: BinaryPrimitives.ReadInt16LittleEndian(d[19..]),
            ThumbRY: BinaryPrimitives.ReadInt16LittleEndian(d[21..]));
        return new XusbState(d[2] == 1, BinaryPrimitives.ReadUInt32LittleEndian(d[5..]), pad);
    }

    internal static byte[] RumbleRequest(byte large, byte small) => [0x00, 0x00, large, small, 0x02];

    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint FileShareReadWrite = 0x3, OpenExisting = 3;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? inBuffer, int inSize,
                                               byte[]? outBuffer, int outSize, out int returned, IntPtr overlapped);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_SizeW(out int len, ref Guid g, string device, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(ref Guid g, string device, char[] buffer, int len, int flags);
}

/// <summary>Estado XUSB: conectado, número de paquete (cambia con cada informe) y XINPUT_GAMEPAD.</summary>
internal readonly record struct XusbState(bool Connected, uint Packet, PadState Pad);
