using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenStreamMS.Services.Seats;

/// <summary>
/// Pantalla virtual de la consola: la parte del monitor principal que le queda a la consola cuando
/// un puesto ocupa otra (ver SeatManager, "mitad de la consola"). Las pantallas IddCx de consola
/// siempre aparecen en la sesión de consola, se creen desde donde se creen (probado el 2026-10-26
/// desde una sesión RDP): el servicio puede crearla desde la sesión 0.
/// <para>
/// La crea el driver propio, OsmsConsoleDisplay (Native\ConsoleDisplay, lo instala OpenStreamMS) y,
/// si no está, SudoVDA (driver de Apollo, protocolo 0.2.x), como antes. Los dos la quitan solos si
/// dejan de recibir pings (perro guardián): si el servicio se cae, la consola vuelve sola a su
/// monitor físico.
/// </para>
/// </summary>
public sealed class VirtualDisplay : IDisposable
{
    private readonly Backend _backend;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _ping;

    /// <summary>Adaptador (LUID, parte baja) y target de la pantalla: identifican su ruta CCD.</summary>
    public uint AdapterLow { get; }
    public uint TargetId { get; }

    private VirtualDisplay(Backend backend, int width, int height, int hz)
    {
        _backend = backend;
        (AdapterLow, TargetId) = backend.Add(width, height, hz);
        int interval = backend.PingIntervalMs;
        _ping = new Thread(() =>
        {
            while (!_cts.Token.WaitHandle.WaitOne(interval))
                try { backend.Ping(); } catch { /* el siguiente lo reintenta */ }
        }) { IsBackground = true, Name = "VirtualDisplay_Ping" };
        _ping.Start();
        Logger.Log($"[VirtualDisplay] Pantalla virtual {width}x{height}@{hz} creada con {backend.Name} " +
                   $"(target {TargetId}, perro guardián {backend.WatchdogDescription}).");
    }

    /// <summary>
    /// Crea la pantalla con el driver propio o, si no está, con SudoVDA; null si no hay ninguno o
    /// la rechazan (entonces queda el respaldo de la barra de aplicación, ConsoleShare).
    /// </summary>
    public static VirtualDisplay? TryCreate(int width, int height, int hz)
    {
        var failures = new List<string>();
        foreach (var open in new Func<Backend?>[] { OsmsConsoleDisplay.TryOpen, SudoVda.TryOpen })
        {
            Backend? backend = null;
            try
            {
                backend = open();
                if (backend is null) continue;
                return new VirtualDisplay(backend, width, height, hz);
            }
            catch (Exception ex)
            {
                failures.Add($"{backend?.Name ?? "?"}: {ex.Message}");
                backend?.Dispose();
            }
        }
        Logger.Warning(failures.Count == 0
            ? "[VirtualDisplay] El driver de pantalla de la consola de OpenStreamMS no está instalado (ni SudoVDA): " +
              "la consola no puede tener su propia parte del monitor. Reinstala OpenStreamMS."
            : $"[VirtualDisplay] No se pudo crear la pantalla virtual ({string.Join("; ", failures)}).");
        return null;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _backend.Remove(); }
        catch (Exception ex) { Logger.Warning($"[VirtualDisplay] No se pudo quitar la pantalla virtual: {ex.Message}"); }
        _backend.Dispose();
        Logger.Log("[VirtualDisplay] Pantalla virtual quitada.");
    }

    // ── Drivers ────────────────────────────────────────────────────────────────

    internal abstract class Backend(SafeFileHandle dev, string name) : IDisposable
    {
        protected SafeFileHandle Dev { get; } = dev;
        public string Name { get; } = name;
        public abstract int PingIntervalMs { get; }
        public abstract string WatchdogDescription { get; }
        public abstract (uint AdapterLow, uint TargetId) Add(int width, int height, int hz);
        public abstract void Ping();
        public abstract void Remove();
        public void Dispose() => Dev.Dispose();

        protected TOut Io<TIn, TOut>(uint code, TIn input) where TIn : struct where TOut : struct
        {
            // Empty mide 1 byte en .NET; al driver se le manda 0, como en las herramientas de pruebas.
            int inSize = typeof(TIn) == typeof(Empty) ? 0 : Marshal.SizeOf<TIn>();
            int outSize = typeof(TOut) == typeof(Empty) ? 0 : Marshal.SizeOf<TOut>();
            IntPtr pin = Marshal.AllocHGlobal(Math.Max(1, inSize)), pout = Marshal.AllocHGlobal(Math.Max(1, outSize));
            try
            {
                if (inSize > 0) Marshal.StructureToPtr(input, pin, false);
                if (!DeviceIoControl(Dev, code, pin, (uint)inSize, pout, (uint)outSize, out _, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"{Name} IOCTL 0x{code:X}");
                return outSize > 0 ? Marshal.PtrToStructure<TOut>(pout) : default;
            }
            finally
            {
                if (inSize > 0) Marshal.DestroyStructure<TIn>(pin);
                Marshal.FreeHGlobal(pin);
                Marshal.FreeHGlobal(pout);
            }
        }
    }

    // FILE_DEVICE_UNKNOWN, METHOD_BUFFERED, FILE_ANY_ACCESS
    private static uint Ctl(uint fn) => (0x22u << 16) | (fn << 2);

    [StructLayout(LayoutKind.Sequential)] private struct Empty { }

    /// <summary>
    /// Driver propio (Native\ConsoleDisplay, contrato en ConsoleDisplayIoctl.h): una pantalla con un
    /// único modo, el pedido; ADD la sustituye si ya había una.
    /// </summary>
    internal sealed class OsmsConsoleDisplay : Backend
    {
        public static readonly Guid Interface = new("8c3f5b6e-2d41-4e7a-9b15-6a0f3c2d9e47");
        public const uint Version = 1;
        public const int MinSide = 320, MaxSide = 8192, MinHz = 24, MaxHz = 500;
        private const uint WatchdogMs = 3000;

        private OsmsConsoleDisplay(SafeFileHandle dev) : base(dev, "OsmsConsoleDisplay") { }

        public static Backend? TryOpen() => Open(Interface) is { } dev ? new OsmsConsoleDisplay(dev) : null;

        public override int PingIntervalMs => (int)WatchdogMs / 3;
        public override string WatchdogDescription => $"{WatchdogMs / 1000} s";

        public override (uint AdapterLow, uint TargetId) Add(int width, int height, int hz)
        {
            var o = Io<AddIn, AddOut>(Ctl(0x900), Request(width, height, hz));
            return (o.AdapterLuidLow, o.TargetId);
        }

        public override void Ping() => Io<Empty, Empty>(Ctl(0x902), default);
        public override void Remove() => Io<Empty, Empty>(Ctl(0x901), default);

        /// <summary>Lo que se pide al driver, dentro de los límites que acepta.</summary>
        internal static AddIn Request(int width, int height, int hz) => new()
        {
            Version = Version,
            Width = (uint)Math.Clamp(width, MinSide, MaxSide),
            Height = (uint)Math.Clamp(height, MinSide, MaxSide),
            RefreshHz = (uint)Math.Clamp(hz > 0 ? hz : 60, MinHz, MaxHz),
            WatchdogMs = WatchdogMs,
        };

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        internal struct AddIn { public uint Version, Width, Height, RefreshHz, WatchdogMs; }
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        internal struct AddOut { public uint Version, TargetId, AdapterLuidLow; public int AdapterLuidHigh; }
    }

    /// <summary>SudoVDA, el driver de Apollo (protocolo 0.2.x): solo si está instalado.</summary>
    private sealed class SudoVda : Backend
    {
        private static readonly Guid Interface = new("e5bcc234-1e0c-418a-a0d4-ef8b7501414d");
        private readonly Guid _monitor = Guid.NewGuid();
        private uint _timeout;

        private SudoVda(SafeFileHandle dev) : base(dev, "SudoVDA") { }

        public static Backend? TryOpen() => Open(Interface) is { } dev ? new SudoVda(dev) : null;

        // Ping a un tercio del timeout del perro guardián (mínimo 1 s).
        public override int PingIntervalMs => (int)Math.Max(1000, _timeout * 1000 / 3);
        public override string WatchdogDescription => $"{_timeout} s";

        public override (uint AdapterLow, uint TargetId) Add(int width, int height, int hz)
        {
            _timeout = Io<Empty, Dog>(Ctl(0x803), default).Timeout;
            var o = Io<AddParams, AddOut>(Ctl(0x800), new AddParams
            {
                W = (uint)width, H = (uint)height, Hz = (uint)hz, Monitor = _monitor,
                Name = Fixed("OSMS-Console"), Serial = Fixed("OSMS0001"),
            });
            return ((uint)(o.Luid & 0xFFFFFFFF), o.Target);
        }

        public override void Ping() => Io<Empty, Empty>(Ctl(0x888), default);
        public override void Remove() => Io<RemoveParams, Empty>(Ctl(0x801), new RemoveParams { Monitor = _monitor });

        private static byte[] Fixed(string s)
        {
            var b = new byte[14];
            Encoding.ASCII.GetBytes(s, 0, Math.Min(13, s.Length), b, 0);
            return b;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AddParams
        {
            public uint W, H, Hz;
            public Guid Monitor;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 14)] public byte[] Name;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 14)] public byte[] Serial;
        }
        [StructLayout(LayoutKind.Sequential)] private struct AddOut { public long Luid; public uint Target; }
        [StructLayout(LayoutKind.Sequential)] private struct RemoveParams { public Guid Monitor; }
        [StructLayout(LayoutKind.Sequential)] private struct Dog { public uint Timeout, Countdown; }
    }

    // ── Apertura por interfaz de dispositivo ───────────────────────────────────

    private static SafeFileHandle? Open(Guid iface)
    {
        var g = iface;
        IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);   // DIGCF_PRESENT | DIGCF_DEVICEINTERFACE
        if (set == -1) return null;
        try
        {
            var d = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d); i++)
            {
                SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out uint size, IntPtr.Zero);
                IntPtr buf = Marshal.AllocHGlobal((int)size);
                try
                {
                    Marshal.WriteInt32(buf, 8);   // cbSize de SP_DEVICE_INTERFACE_DETAIL_DATA_W en x64
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref d, buf, size, out _, IntPtr.Zero)) continue;
                    var h = CreateFile(Marshal.PtrToStringUni(buf + 4)!, 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
                    if (!h.IsInvalid) return h;
                    h.Dispose();
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return null;
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct SP_DEVICE_INTERFACE_DATA { public uint cbSize; public Guid Class; public uint Flags; public IntPtr Reserved; }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuf, uint inSize, IntPtr outBuf, uint outSize, out uint ret, IntPtr ov);
    [DllImport("setupapi", SetLastError = true)] private static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr hwnd, uint flags);
    [DllImport("setupapi", SetLastError = true)] private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid g, uint i, ref SP_DEVICE_INTERFACE_DATA d);
    [DllImport("setupapi", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA d, IntPtr detail, uint size, out uint req, IntPtr info);
    [DllImport("setupapi")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
}
