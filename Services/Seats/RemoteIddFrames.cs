using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace OpenStreamMS.Services.Seats;

/// <summary>
/// Lee los fotogramas que RemoteIdd publica para una sesión, con el contrato de
/// Native/RemoteIdd/SharedFrame.h: el mismo camino que Sunshine con <c>capture = remoteidd</c>
/// (FrameConsumer.cpp). El agente del puesto lo usa cuando Desktop Duplication no funciona: en
/// Windows 10, DuplicateOutput da E_UNEXPECTED en una sesión RDP reconectada hasta que la sesión
/// se cierra, y RemoteIdd sigue entregando la imagen.
/// </summary>
/// <remarks>
/// Solo abre objetos que ya existen (los crea el driver) y nunca bloquea al driver: la textura
/// compartida se toma con su keyed mutex, se copia y se suelta enseguida.
/// </remarks>
internal sealed unsafe class RemoteIddFrames : IDisposable
{
    // RemoteIddSharedSlot (pack 8): Version, SessionId, Seq y RemoteIddFrameInfo desde el byte 16.
    private const int OffVersion = 0, OffSeq = 8, OffFrame = 16, SlotSize = 72;
    private const uint SharedVersion = 2;
    private const int WaitAbandoned = 0x80;

    /// <summary>Descriptor del fotograma más reciente (RemoteIddFrameInfo).</summary>
    internal readonly record struct FrameInfo(
        uint Width, uint Height, uint DxgiFormat, uint ProducerPid, ulong SharedTextureHandle,
        ulong FrameId, long QpcPresent, uint TextureGeneration);

    private readonly ID3D11Device1 _device;
    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte* _slot;
    private readonly EventWaitHandle _ready;
    private readonly EventWaitHandle _done;

    private ID3D11Texture2D? _texture;
    private IDXGIKeyedMutex? _mutex;
    private uint _producerPid, _generation;
    private bool _held;

    /// <summary>Sesión de Terminal Services cuyos fotogramas se leen.</summary>
    public uint SessionId { get; }

    private RemoteIddFrames(uint sessionId, ID3D11Device1 device, MemoryMappedFile map,
                            MemoryMappedViewAccessor view, byte* slot, EventWaitHandle ready, EventWaitHandle done)
    {
        SessionId = sessionId;
        _device = device;
        _map = map;
        _view = view;
        _slot = slot;
        _ready = ready;
        _done = done;
    }

    /// <summary>
    /// Abre el slot y los eventos de RemoteIdd de la sesión. null si la sesión no va por RemoteIdd
    /// (o el driver aún no los ha creado) o si la versión del contrato no es la esperada.
    /// </summary>
    /// <param name="device">Dispositivo en el que se abrirá la textura compartida: el del adaptador
    /// de la pantalla de la sesión, que es en el que renderiza el driver.</param>
    /// <param name="ns">Prefijo de los nombres: <c>Global\</c>; los tests usan <c>Local\</c>.</param>
    public static RemoteIddFrames? TryOpen(uint sessionId, ID3D11Device device, string ns = @"Global\")
    {
        MemoryMappedFile? map = null;
        MemoryMappedViewAccessor? view = null;
        EventWaitHandle? ready = null, done = null;
        try
        {
            map = MemoryMappedFile.OpenExisting($"{ns}OsmsRidd{sessionId}Slot", MemoryMappedFileRights.Read);
            view = map.CreateViewAccessor(0, SlotSize, MemoryMappedFileAccess.Read);
            byte* p = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            p += view.PointerOffset;
            if (*(uint*)(p + OffVersion) != SharedVersion ||
                !EventWaitHandle.TryOpenExisting($"{ns}OsmsRidd{sessionId}FrameReady", out ready) ||
                !EventWaitHandle.TryOpenExisting($"{ns}OsmsRidd{sessionId}FrameDone", out done))
            {
                view.SafeMemoryMappedViewHandle.ReleasePointer();
                throw new InvalidDataException();
            }
            return new RemoteIddFrames(sessionId, device.QueryInterface<ID3D11Device1>(), map, view, p, ready, done);
        }
        catch (Exception)
        {
            ready?.Dispose();
            done?.Dispose();
            view?.Dispose();
            map?.Dispose();
            return null;
        }
    }

    /// <summary>Espera a que el driver avise de un fotograma nuevo (evento de autorreinicio).</summary>
    /// <remarks>Con Sunshine leyendo la misma sesión no se debe usar: el aviso solo despierta a uno.</remarks>
    public bool WaitReady(int timeoutMs) => _ready.WaitOne(timeoutMs);

    /// <summary>Descriptor coherente del fotograma más reciente (seqlock); null si el driver seguía escribiendo.</summary>
    public FrameInfo? Latest()
    {
        for (int i = 0; i < 1000; i++)
        {
            long before = Volatile.Read(ref *(long*)(_slot + OffSeq));
            if ((before & 1) != 0) { Thread.SpinWait(1); continue; }
            Interlocked.MemoryBarrier();
            byte* f = _slot + OffFrame;
            var info = new FrameInfo(
                Width: *(uint*)(f + 0), Height: *(uint*)(f + 4), DxgiFormat: *(uint*)(f + 16),
                ProducerPid: *(uint*)(f + 20), SharedTextureHandle: *(ulong*)(f + 24),
                FrameId: *(ulong*)(f + 32), QpcPresent: *(long*)(f + 40), TextureGeneration: *(uint*)(f + 52));
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref *(long*)(_slot + OffSeq)) == before) return info;
        }
        return null;
    }

    /// <summary>
    /// Toma la textura del fotograma más reciente (la reabre si el driver la recreó). Hasta
    /// <see cref="Release"/> el driver no puede escribirla: hay que copiarla y soltarla enseguida.
    /// </summary>
    public bool TryAcquire(int timeoutMs, out ID3D11Texture2D texture, out FrameInfo info)
    {
        texture = null!;
        info = default;
        if (_held || Latest() is not { FrameId: not 0 } f || !OpenTexture(f)) return false;

        int hr = AcquireSync(_mutex!, 0, (uint)timeoutMs);
        if (hr != 0 && hr != WaitAbandoned) return false;
        _held = true;

        // Si la textura se recreó mientras se esperaba, su contenido ya no es el de f.
        if (Latest() is { } now && now.TextureGeneration != f.TextureGeneration)
        {
            Release();
            return false;
        }
        texture = _texture!;
        info = f;
        return true;
    }

    /// <summary>Suelta la textura tomada con <see cref="TryAcquire"/> y avisa al driver, como Sunshine.</summary>
    public void Release()
    {
        if (!_held) return;
        _mutex!.ReleaseSync(0);
        _held = false;
        _done.Set();
    }

    private bool OpenTexture(FrameInfo f)
    {
        if (_texture is not null && f.ProducerPid == _producerPid && f.TextureGeneration == _generation) return true;
        _mutex?.Dispose();
        _texture?.Dispose();
        _mutex = null;
        _texture = null;

        // El handle es del proceso del driver (WUDFHost): se duplica a este, se abre y se cierra la copia.
        IntPtr h;
        try { h = HandleBroker.DuplicateHandleTo((int)f.ProducerPid, new IntPtr((long)f.SharedTextureHandle), Environment.ProcessId); }
        catch (Exception) { return false; }
        try
        {
            var tex = _device.OpenSharedResource1<ID3D11Texture2D>(h);
            _mutex = tex.QueryInterface<IDXGIKeyedMutex>();
            _texture = tex;
            _producerPid = f.ProducerPid;
            _generation = f.TextureGeneration;
            return true;
        }
        catch (Exception) { return false; }
        finally { CloseHandle(h); }
    }

    /// <summary>AcquireSync crudo: devuelve el HRESULT (WAIT_TIMEOUT y WAIT_ABANDONED son "éxitos").</summary>
    private static int AcquireSync(IDXGIKeyedMutex km, ulong key, uint ms)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, ulong, uint, int>)(*(void***)km.NativePointer)[8];
        return fn(km.NativePointer, key, ms);
    }

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    public void Dispose()
    {
        Release();
        _mutex?.Dispose();
        _texture?.Dispose();
        _device.Dispose();
        _ready.Dispose();
        _done.Dispose();
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _map.Dispose();
    }
}
