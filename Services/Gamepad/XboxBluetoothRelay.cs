using OpenStreamMS.Services.Seats;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace OpenStreamMS.Services.Gamepad;

/// <summary>
/// Mensajes de tamaño fijo entre el puente del servicio (<see cref="XboxBluetoothBridge"/>) y el
/// lector de la consola (<see cref="XboxBluetoothRelay"/>).
/// <list type="bullet">
/// <item>Lector → servicio, 16 bytes: tipo (1 = estado, 2 = el mando no está), 0, botones,
/// gatillo izquierdo, gatillo derecho, LX, LY, RX, RY (como XINPUT_GAMEPAD), 0, 0.</item>
/// <item>Servicio → lector, 4 bytes: 3, motor grande, motor pequeño, 0.</item>
/// </list>
/// </summary>
internal static class XboxBluetoothWire
{
    public const int StateSize = 16, RumbleSize = 4;
    private const byte KindState = 1, KindGone = 2, KindRumble = 3;

    public static byte[] State(in PadState s)
    {
        var f = new byte[StateSize];
        f[0] = KindState;
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(2), s.Buttons);
        f[4] = s.LeftTrigger;
        f[5] = s.RightTrigger;
        BinaryPrimitives.WriteInt16LittleEndian(f.AsSpan(6), s.ThumbLX);
        BinaryPrimitives.WriteInt16LittleEndian(f.AsSpan(8), s.ThumbLY);
        BinaryPrimitives.WriteInt16LittleEndian(f.AsSpan(10), s.ThumbRX);
        BinaryPrimitives.WriteInt16LittleEndian(f.AsSpan(12), s.ThumbRY);
        return f;
    }

    public static byte[] Gone()
    {
        var f = new byte[StateSize];
        f[0] = KindGone;
        return f;
    }

    /// <summary>Estado del mensaje, o null si dice que el mando no está (o no es un mensaje válido).</summary>
    public static PadState? ReadState(ReadOnlySpan<byte> f) =>
        f.Length < StateSize || f[0] != KindState ? null
        : new PadState(
            Buttons: BinaryPrimitives.ReadUInt16LittleEndian(f[2..]),
            LeftTrigger: f[4],
            RightTrigger: f[5],
            ThumbLX: BinaryPrimitives.ReadInt16LittleEndian(f[6..]),
            ThumbLY: BinaryPrimitives.ReadInt16LittleEndian(f[8..]),
            ThumbRX: BinaryPrimitives.ReadInt16LittleEndian(f[10..]),
            ThumbRY: BinaryPrimitives.ReadInt16LittleEndian(f[12..]));

    public static byte[] Rumble(byte large, byte small) => [KindRumble, large, small, 0];

    public static (byte Large, byte Small)? ReadRumble(ReadOnlySpan<byte> f) =>
        f.Length < RumbleSize || f[0] != KindRumble ? null : (f[1], f[2]);

    /// <summary>Lee exactamente <paramref name="buffer"/>.Length bytes. False si el otro extremo cerró.</summary>
    public static bool ReadFrame(Stream stream, byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = stream.Read(buffer, read, buffer.Length - read);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }
}

/// <summary>
/// <c>--xbox-bt-relay &lt;tubería&gt; &lt;colección&gt;</c>: lee un mando Xbox Bluetooth en la sesión de
/// consola y le pasa su estado al servicio. xinputhid reescribe la colección HID de estos mandos
/// (informe de entrada de 16 bytes, ninguno de salida y sin informes para ReadFile) y su interfaz
/// XUSB solo atiende a la consola, así que ni el servicio (sesión 0) ni la sesión destino pueden
/// leerlo. Este proceso corre como SYSTEM en la consola y abre esa interfaz pese al jail sin sesión
/// porque el ejecutable está en la lista blanca de HidHide mientras hay puentes. Lo lanza y lo para
/// el servicio; acaba cuando el servicio cierra la tubería.
/// </summary>
internal static class XboxBluetoothRelay
{
    /// <summary>Cada cuánto se mira el estado: un mando BLE manda un informe cada 7,5-15 ms.</summary>
    private const long PollTicks = 20_000;   // 2 ms en unidades de 100 ns

    /// <summary>Devuelve el código de salida.</summary>
    public static int Run(string[] args)
    {
        if (args.Length < 3 || string.IsNullOrWhiteSpace(args[1]) || string.IsNullOrWhiteSpace(args[2])) return 2;
        if (!WindowsIdentity.GetCurrent().IsSystem) return 2;
        string node = args[2];
        try
        {
            // Asíncrona: con un handle síncrono Windows serializa la E/S y la lectura que espera la
            // vibración bloquearía el envío del estado.
            using var pipe = new NamedPipeClientStream(".", args[1], PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(10_000);
            SeatPipes.RequireServiceServer(pipe);
            new Reader(pipe, node).Run();
            return 0;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or ObjectDisposedException)
        {
            Logger.Warning($"[Gamepad] Lector de {node}: {ex.Message}");
            return 1;
        }
    }

    private sealed class Reader(NamedPipeClientStream pipe, string node)
    {
        private readonly object _lock = new();
        private XusbDevice? _device;
        private volatile bool _stopping;

        public void Run()
        {
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            new Thread(ListenRumble) { IsBackground = true, Name = "Xbox BT vibración" }.Start();
            using var timer = new PollTimer();
            string? lastError = null;
            bool gone = false, sent = false;
            uint packet = 0;
            try
            {
                while (!_stopping)
                {
                    XusbDevice? device;
                    lock (_lock) device = _device;
                    string? error = null;
                    if (device is null)
                    {
                        device = XusbDevice.Open(node, out error);
                        if (device is not null)
                        {
                            lock (_lock) _device = device;
                            Logger.Log($"[Gamepad] {node}: leído desde la consola por XInput " +
                                       $"(XUSB 0x{device.Version:X4}, {device.Vendor:X4}:{device.Product:X4}).");
                            lastError = null;
                            sent = false;
                        }
                    }
                    if (device is not null)
                    {
                        bool ok;
                        XusbState state;
                        int code;
                        lock (_lock) ok = device.TryGetState(out state, out code);
                        if (ok)
                        {
                            if (!sent || state.Packet != packet)
                            {
                                pipe.Write(XboxBluetoothWire.State(state.Pad));
                                packet = state.Packet;
                                sent = true;
                                gone = false;
                            }
                            timer.Wait(PollTicks);
                            continue;
                        }
                        error = code == 1167 ? "apagado, dormido o fuera de alcance" : $"XInput {code}";
                        lock (_lock) { _device = null; device.Dispose(); }
                    }
                    if (error != lastError) Logger.Log($"[Gamepad] Esperando a {node}: {error}");
                    lastError = error;
                    if (!gone) { pipe.Write(XboxBluetoothWire.Gone()); gone = true; }
                    Thread.Sleep(1000);
                }
            }
            finally
            {
                lock (_lock)
                {
                    _device?.SetRumble(0, 0);   // que no se quede vibrando
                    _device?.Dispose();
                    _device = null;
                }
            }
        }

        /// <summary>Vibración que manda el servicio; si cierra la tubería, se acaba.</summary>
        private void ListenRumble()
        {
            var frame = new byte[XboxBluetoothWire.RumbleSize];
            try
            {
                while (XboxBluetoothWire.ReadFrame(pipe, frame))
                    if (XboxBluetoothWire.ReadRumble(frame) is { } r)
                        lock (_lock) _device?.SetRumble(r.Large, r.Small);
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            _stopping = true;
        }
    }

    /// <summary>Espera de alta resolución (Thread.Sleep va a saltos de hasta 15,6 ms).</summary>
    private sealed class PollTimer : IDisposable
    {
        private readonly IntPtr _timer = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);

        public void Wait(long ticks)
        {
            long due = -ticks;
            if (_timer == IntPtr.Zero || !SetWaitableTimer(_timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                Thread.Sleep(1);
                return;
            }
            WaitForSingleObject(_timer, Infinite);
        }

        public void Dispose()
        {
            if (_timer != IntPtr.Zero) CloseHandle(_timer);
        }

        private const uint CreateWaitableTimerHighResolution = 0x2, TimerAllAccess = 0x1F0003, Infinite = 0xFFFFFFFF;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr arg, bool resume);
        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
