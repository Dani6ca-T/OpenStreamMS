using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace OpenStreamMS.Services.Seats;

/// <summary>
/// Pasa a SDR los fotogramas de una sesión en HDR, para el anillo del puesto (B8G8R8A8, sRGB).
/// <para>
/// Con la sesión en HDR (RemoteIdd con OsmsHdr = 1), el escritorio es FP16 scRGB: 1.0 = 80 nits, y
/// Windows pinta el contenido SDR al "blanco SDR" de la pantalla (200 nits en RemoteIdd, o lo que
/// diga el control de brillo SDR de la sesión). DuplicateOutput a secas entrega 8 bits recortando
/// el scRGB en 1.0 sin tener en cuenta ese blanco, y en el puesto todo lo claro salía quemado.
/// Aquí el blanco SDR pasa a ser el blanco de la imagen, como lo vería un monitor SDR: el
/// escritorio y las ventanas quedan igual que sin HDR, y lo más brillante que el blanco SDR se
/// recorta.
/// </para>
/// </summary>
/// <remarks>
/// Solo se usa en el hilo de captura del agente (el contexto inmediato de D3D11 no admite dos
/// hilos). El fotograma se copia antes a una textura propia con ShaderResource: ni la de Desktop
/// Duplication ni la de RemoteIdd tienen por qué admitir una vista de shader.
/// </remarks>
internal sealed class HdrToSdr : IDisposable
{
    /// <summary>Formato de un escritorio en HDR (DXGI 10): scRGB lineal.</summary>
    public const Format HdrFormat = Format.R16G16B16A16_Float;

    /// <summary>Nits de 1.0 en scRGB.</summary>
    public const float ScRgbWhiteNits = 80f;

    /// <summary>Blanco SDR si Windows no lo dice: el que fija RemoteIdd (kHdrSdrWhiteNits).</summary>
    public const float DefaultSdrWhiteNits = 200f;

    private const string Hlsl = @"
float4 vs_main(uint id : SV_VertexID) : SV_POSITION {
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}
Texture2D<float4> src : register(t0);
cbuffer Params : register(b0) { float scale; float3 pad; };
float3 LinearToSrgb(float3 c) {
    float3 lo = c * 12.92;
    float3 hi = 1.055 * pow(c, 1.0 / 2.4) - 0.055;
    return lerp(hi, lo, step(c, 0.0031308));
}
float4 ps_main(float4 pos : SV_POSITION) : SV_TARGET {
    float3 c = saturate(src.Load(int3(pos.xy, 0)).rgb * scale);
    return float4(LinearToSrgb(c), 1.0);
}";

    private readonly ID3D11Device _dev;
    private readonly Func<float?> _sdrWhite;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11Buffer _params;
    private readonly Dictionary<IntPtr, ID3D11RenderTargetView> _targets = [];
    private ID3D11Texture2D? _copy;
    private ID3D11ShaderResourceView? _srv;
    private float _scale = float.NaN;
    private float _whiteNits;
    private long _nextWhiteQuery;

    /// <param name="sdrWhiteNits">Blanco SDR de la pantalla capturada (null si no se sabe); se vuelve
    /// a preguntar cada 2 s por si cambia el control de brillo SDR de la sesión.</param>
    public HdrToSdr(ID3D11Device dev, Func<float?> sdrWhiteNits)
    {
        _dev = dev;
        _sdrWhite = sdrWhiteNits;
        var vsBlob = Compiler.Compile(Hlsl, "vs_main", "hdr-to-sdr.hlsl", "vs_4_0");
        var psBlob = Compiler.Compile(Hlsl, "ps_main", "hdr-to-sdr.hlsl", "ps_4_0");
        _vs = dev.CreateVertexShader(vsBlob.Span);
        _ps = dev.CreatePixelShader(psBlob.Span);
        _params = dev.CreateBuffer(16, BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 0);
    }

    /// <summary>Blanco SDR en uso (nits), tras la última conversión.</summary>
    public float WhiteNits => _whiteNits;

    /// <summary>Factor de scRGB a la imagen SDR: el blanco SDR queda en 1.0.</summary>
    internal static float Scale(float sdrWhiteNits) => ScRgbWhiteNits / Math.Clamp(sdrWhiteNits, ScRgbWhiteNits, 480f);

    /// <summary>
    /// Escribe <paramref name="src"/> (FP16 scRGB) en <paramref name="dst"/> (B8G8R8A8 con
    /// RenderTarget, del mismo tamaño) pasado a SDR.
    /// </summary>
    public void Convert(ID3D11DeviceContext ctx, ID3D11Texture2D src, ID3D11Texture2D dst)
    {
        if (Environment.TickCount64 >= _nextWhiteQuery)
        {
            _nextWhiteQuery = Environment.TickCount64 + 2000;
            _whiteNits = _sdrWhite() is > 0 and var nits ? nits : DefaultSdrWhiteNits;
        }
        float scale = Scale(_whiteNits);
        if (scale != _scale)
        {
            Span<float> data = [scale, 0, 0, 0];
            ctx.UpdateSubresource(data, _params, 0, 0, 0, null);
            _scale = scale;
        }

        var sd = src.Description;
        if (_copy is null || _copy.Description.Width != sd.Width || _copy.Description.Height != sd.Height)
        {
            _srv?.Dispose();
            _copy?.Dispose();
            _copy = _dev.CreateTexture2D(new Texture2DDescription
            {
                Width = sd.Width,
                Height = sd.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = HdrFormat,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
            });
            _srv = _dev.CreateShaderResourceView(_copy, null);
        }
        ctx.CopyResource(_copy, src);

        if (!_targets.TryGetValue(dst.NativePointer, out var rtv))
            _targets[dst.NativePointer] = rtv = _dev.CreateRenderTargetView(dst, null);
        var dd = dst.Description;

        ctx.OMSetRenderTargets(rtv, null);
        ctx.RSSetViewport(0, 0, dd.Width, dd.Height, 0, 1);
        ctx.OMSetBlendState(null);
        ctx.IASetInputLayout(null);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_vs);
        ctx.PSSetShader(_ps);
        ctx.PSSetShaderResource(0, _srv!);
        ctx.PSSetConstantBuffer(0, _params);
        ctx.Draw(3, 0);
        // Soltar la textura del anillo y la copia: el presentador las usa desde otro proceso.
        ctx.PSSetShaderResource(0, null!);
        ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!, null);
    }

    public void Dispose()
    {
        foreach (var rtv in _targets.Values) rtv.Dispose();
        _targets.Clear();
        _srv?.Dispose();
        _copy?.Dispose();
        _params.Dispose();
        _ps.Dispose();
        _vs.Dispose();
    }
}
