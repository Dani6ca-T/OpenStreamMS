using System.IO.MemoryMappedFiles;
using OpenStreamMS.Services.Seats;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace OpenStreamMS.Tests;

/// <summary>
/// El agente del puesto lee la imagen de RemoteIdd cuando Desktop Duplication no funciona (Windows 10
/// tras reconectar la sesión). Aquí un driver falso publica slot, eventos y textura en Local\, con el
/// mismo contrato que Native/RemoteIdd/SharedFrame.h.
/// </summary>
public sealed class RemoteIddFramesTests
{
    private const string Ns = @"Local\";
    private const uint Bgra = 87;   // DXGI_FORMAT_B8G8R8A8_UNORM

    private static uint NewSession() => 0x70000000u + (uint)Random.Shared.Next(1, 0x0FFFFFFF);

    /// <summary>Objetos con nombre y textura compartida, como los crea RemoteIdd.</summary>
    private sealed class FakeDriver : IDisposable
    {
        private readonly MemoryMappedFile _map;
        private readonly MemoryMappedViewAccessor _view;
        private long _seq;
        public readonly EventWaitHandle Ready, Done;

        public FakeDriver(uint session, uint version = 2)
        {
            _map = MemoryMappedFile.CreateNew($"{Ns}OsmsRidd{session}Slot", 72);
            _view = _map.CreateViewAccessor(0, 72);
            _view.Write(0, version);
            _view.Write(4, session);
            Ready = new EventWaitHandle(false, EventResetMode.AutoReset, $"{Ns}OsmsRidd{session}FrameReady");
            Done = new EventWaitHandle(false, EventResetMode.AutoReset, $"{Ns}OsmsRidd{session}FrameDone");
        }

        /// <summary>Seqlock a medio escribir: el consumidor no debe leer nada.</summary>
        public void BeginWrite() => _view.Write(8, ++_seq);

        public void Publish(uint width, uint height, IntPtr handle, ulong frameId, uint generation, long qpc = 1234)
        {
            _view.Write(8, ++_seq);   // impar: escribiendo
            _view.Write(16, width);
            _view.Write(20, height);
            _view.Write(24, 60000u);
            _view.Write(28, 1000u);
            _view.Write(32, Bgra);
            _view.Write(36, (uint)Environment.ProcessId);
            _view.Write(40, (ulong)handle.ToInt64());
            _view.Write(48, frameId);
            _view.Write(56, qpc);
            _view.Write(64, 0u);
            _view.Write(68, generation);
            _view.Write(8, ++_seq);   // par: listo
            Ready.Set();
        }

        public void Dispose()
        {
            Ready.Dispose();
            Done.Dispose();
            _view.Dispose();
            _map.Dispose();
        }
    }

    /// <summary>Textura del driver: compartida por handle NT con keyed mutex, pintada de un color.</summary>
    private sealed class SharedTexture : IDisposable
    {
        public readonly ID3D11Texture2D Texture;
        public readonly IDXGIKeyedMutex Mutex;
        public readonly IntPtr Handle;

        public SharedTexture(ID3D11Device dev, ID3D11DeviceContext ctx, uint width, uint height, Color4 color)
        {
            Texture = dev.CreateTexture2D(new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                MiscFlags = ResourceOptionFlags.SharedNTHandle | ResourceOptionFlags.SharedKeyedMutex,
            });
            Mutex = Texture.QueryInterface<IDXGIKeyedMutex>();
            using (var r1 = Texture.QueryInterface<IDXGIResource1>())
                Handle = r1.CreateSharedHandle(null, unchecked((Vortice.DXGI.SharedResourceFlags)(int)0x80000001), null);
            Assert.True(SeatAgent.TryAcquire(Mutex, 0, 1000));
            using (var rtv = dev.CreateRenderTargetView(Texture))
                ctx.ClearRenderTargetView(rtv, color);
            ctx.Flush();
            Mutex.ReleaseSync(0);
        }

        public void Dispose()
        {
            Mutex.Dispose();
            Texture.Dispose();
        }
    }

    private static bool TryCreateDevice(out ID3D11Device dev, out ID3D11DeviceContext ctx)
    {
        dev = null!;
        ctx = null!;
        var r = D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device? d, out ID3D11DeviceContext? c);
        if (r.Failure || d is null || c is null) return false;
        dev = d;
        ctx = c;
        return true;
    }

    /// <summary>Primer píxel (B, G, R, A) de una textura del dispositivo del consumidor.</summary>
    private static byte[] FirstPixel(ID3D11Device dev, ID3D11DeviceContext ctx, ID3D11Texture2D tex)
    {
        var desc = tex.Description;
        desc.Usage = ResourceUsage.Staging;
        desc.BindFlags = BindFlags.None;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        desc.MiscFlags = ResourceOptionFlags.None;
        using var staging = dev.CreateTexture2D(desc);
        ctx.CopyResource(staging, tex);
        var map = ctx.Map(staging, 0, MapMode.Read);
        try
        {
            var px = new byte[4];
            System.Runtime.InteropServices.Marshal.Copy(map.DataPointer, px, 0, 4);
            return px;
        }
        finally { ctx.Unmap(staging, 0); }
    }

    [Fact]
    public void NothingOpensWithoutTheDriverObjects()
    {
        if (!TryCreateDevice(out var dev, out var ctx)) return;
        using (dev)
        using (ctx)
            Assert.Null(RemoteIddFrames.TryOpen(NewSession(), dev, Ns));
    }

    [Fact]
    public void AnotherContractVersionIsNotRead()
    {
        if (!TryCreateDevice(out var dev, out var ctx)) return;
        uint session = NewSession();
        using var driver = new FakeDriver(session, version: 1);
        using (dev)
        using (ctx)
            Assert.Null(RemoteIddFrames.TryOpen(session, dev, Ns));
    }

    [Fact]
    public void ReadsTheLatestFrameAndHandsTheTextureBack()
    {
        if (!TryCreateDevice(out var pdev, out var pctx) || !TryCreateDevice(out var dev, out var ctx)) return;
        using var _p = pdev;
        using var _pc = pctx;
        using var _d = dev;
        using var _c = ctx;
        uint session = NewSession();
        using var driver = new FakeDriver(session);
        using var red = new SharedTexture(pdev, pctx, 64, 32, new Color4(1, 0, 0, 1));

        using var ridd = RemoteIddFrames.TryOpen(session, dev, Ns);
        Assert.NotNull(ridd);
        Assert.Equal(session, ridd!.SessionId);
        Assert.Equal(0ul, ridd.Latest()!.Value.FrameId);   // aún sin fotogramas
        Assert.False(ridd.TryAcquire(10, out _, out _));

        driver.Publish(64, 32, red.Handle, frameId: 7, generation: 1);
        Assert.True(ridd.WaitReady(100));
        Assert.True(ridd.TryAcquire(100, out var tex, out var info));
        Assert.Equal((64u, 32u, Bgra, 7ul, 1234L), (info.Width, info.Height, info.DxgiFormat, info.FrameId, info.QpcPresent));
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, FirstPixel(dev, ctx, tex));   // BGRA rojo
        Assert.False(ridd.TryAcquire(10, out _, out _));   // ya la tiene

        // Mientras el consumidor la tiene, el driver no puede escribirla; al soltarla, sí, y se le avisa.
        Assert.False(SeatAgent.TryAcquire(red.Mutex, 0, 0));
        ridd.Release();
        Assert.True(driver.Done.WaitOne(0));
        Assert.True(SeatAgent.TryAcquire(red.Mutex, 0, 100));
        red.Mutex.ReleaseSync(0);
    }

    [Fact]
    public void ReopensTheTextureWhenTheDriverRecreatesIt()
    {
        if (!TryCreateDevice(out var pdev, out var pctx) || !TryCreateDevice(out var dev, out var ctx)) return;
        using var _p = pdev;
        using var _pc = pctx;
        using var _d = dev;
        using var _c = ctx;
        uint session = NewSession();
        using var driver = new FakeDriver(session);
        using var red = new SharedTexture(pdev, pctx, 16, 16, new Color4(1, 0, 0, 1));
        using var blue = new SharedTexture(pdev, pctx, 16, 16, new Color4(0, 0, 1, 1));
        using var ridd = RemoteIddFrames.TryOpen(session, dev, Ns)!;

        driver.Publish(16, 16, red.Handle, frameId: 1, generation: 1);
        Assert.True(ridd.TryAcquire(100, out var t1, out _));
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, FirstPixel(dev, ctx, t1));
        ridd.Release();

        // Reconexión o cambio de modo: textura nueva, generación nueva.
        driver.Publish(16, 16, blue.Handle, frameId: 2, generation: 2);
        Assert.True(ridd.TryAcquire(100, out var t2, out var info));
        Assert.Equal(2u, info.TextureGeneration);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, FirstPixel(dev, ctx, t2));
        ridd.Release();
    }

    [Fact]
    public void NothingIsReadWhileTheDriverIsWriting()
    {
        if (!TryCreateDevice(out var dev, out var ctx)) return;
        using var _d = dev;
        using var _c = ctx;
        uint session = NewSession();
        using var driver = new FakeDriver(session);
        using var ridd = RemoteIddFrames.TryOpen(session, dev, Ns)!;

        driver.BeginWrite();   // seqlock impar
        Assert.Null(ridd.Latest());
        Assert.False(ridd.TryAcquire(10, out _, out _));
    }

    [Theory]
    [InlineData(unchecked((int)0x8000FFFF), 1, false)]   // E_UNEXPECTED: Windows 10 tras reconectar
    [InlineData(unchecked((int)0x8000FFFF), 2, true)]
    [InlineData(unchecked((int)0x80070005), 2, false)]   // E_ACCESSDENIED: cambio de escritorio
    [InlineData(unchecked((int)0x80070005), 7, false)]
    [InlineData(unchecked((int)0x80070005), 8, true)]
    public void OnlyTheWindows10FailureLeavesDuplicationAtOnce(int hresult, int failures, bool giveUp) =>
        Assert.Equal(giveUp, SeatAgent.GiveUpOnDuplication(new System.Runtime.InteropServices.COMException("x", hresult), failures));

    // AcquireNextFrame que falla (INVALID_CALL en Windows 10 con el agente en marcha al reconectar):
    // se rehace la captura en el acto, luego con pausa, y una sesión de RemoteIdd acaba leyendo del driver.
    [Theory]
    [InlineData(1, true, "Recapture")]
    [InlineData(2, true, "WaitAndRecapture")]
    [InlineData(7, true, "WaitAndRecapture")]
    [InlineData(8, true, "RemoteIdd")]
    [InlineData(8, false, "WaitAndRecapture")]   // sin RemoteIdd: sigue con DDA
    [InlineData(50, false, "WaitAndRecapture")]
    public void AFailingDuplicationIsRebuiltAndThenLeftForRemoteIdd(int failures, bool riddFallback, string expected) =>
        Assert.Equal(expected, SeatAgent.AfterAcquireFailure(failures, riddFallback).ToString());

    [Fact]
    public void ExclusiveSeatsLetTheAgentWaitForTheDriver()
    {
        var seat = new Seat { ExclusiveSession = true };
        Assert.Equal("--exclusive", SeatManager.AgentArgs(seat));
        seat.ExclusiveSession = false;
        Assert.Equal("", SeatManager.AgentArgs(seat));
    }
}
