using System.Runtime.InteropServices;
using OpenStreamMS.Services.Seats;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;

namespace OpenStreamMS.Tests;

/// <summary>
/// El puesto con la sesión en HDR: los fotogramas FP16 scRGB se pasan a SDR con el blanco SDR de la
/// sesión como blanco de la imagen (antes salían quemados).
/// </summary>
public class HdrToSdrTests
{
    [Theory]
    [InlineData(80f, 1f)]
    [InlineData(200f, 0.4f)]       // RemoteIdd en HDR
    [InlineData(480f, 80f / 480f)]
    [InlineData(40f, 1f)]          // por debajo de 80 nits no se aclara
    [InlineData(1000f, 80f / 480f)]
    public void ScaleMakesSdrWhiteTheImageWhite(float nits, float expected) =>
        Assert.Equal(expected, HdrToSdr.Scale(nits), 5);

    [Theory]
    [InlineData(1000u, 80f)]
    [InlineData(2500u, 200f)]      // lo que fija RemoteIdd
    [InlineData(6000u, 480f)]
    public void SdrWhiteLevelIsThousandthsOf80Nits(uint level, float nits) =>
        Assert.Equal(nits, DisplayTopology.SdrWhiteFromLevel(level), 3);

    [Fact]
    public void ConvertsScRgbToSrgbWithTheSdrWhite()
    {
        var r = D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_0], out ID3D11Device? dev, out ID3D11DeviceContext? ctx);
        Assert.True(r.Success && dev is not null && ctx is not null, "WARP siempre está en Windows");
        using (dev)
        using (ctx)
        {
            // 2x2 en scRGB (1.0 = 80 nits), con el blanco SDR a 200 nits (2.5):
            //   blanco SDR -> 255; negro -> 0; gris sRGB 0.5 (lineal 0.214 x 2.5) -> 128;
            //   rojo más brillante que el blanco SDR -> se recorta a 255.
            Half[] pixels =
            [
                (Half)2.5f, (Half)2.5f, (Half)2.5f, (Half)1f,      (Half)0f, (Half)0f, (Half)0f, (Half)1f,
                (Half)0.5349f, (Half)0.5349f, (Half)0.5349f, (Half)1f, (Half)10f, (Half)0f, (Half)0f, (Half)1f,
            ];
            using var src = dev.CreateTexture2D(Desc(HdrToSdr.HdrFormat, BindFlags.ShaderResource));
            ctx.UpdateSubresource(pixels, src, 0, 2 * 8, 0, null);
            using var dst = dev.CreateTexture2D(Desc(Format.B8G8R8A8_UNorm, BindFlags.RenderTarget | BindFlags.ShaderResource));

            using (var hdr = new HdrToSdr(dev, () => 200f))
            {
                hdr.Convert(ctx, src, dst);
                Assert.Equal(200f, hdr.WhiteNits);
            }

            var readDesc = Desc(Format.B8G8R8A8_UNorm, BindFlags.None);
            readDesc.Usage = ResourceUsage.Staging;
            readDesc.CPUAccessFlags = CpuAccessFlags.Read;
            using var read = dev.CreateTexture2D(readDesc);
            ctx.CopyResource(read, dst);
            var map = ctx.Map(read, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            var px = new byte[2][];
            try
            {
                px[0] = new byte[8];
                px[1] = new byte[8];
                Marshal.Copy(map.DataPointer, px[0], 0, 8);
                Marshal.Copy(map.DataPointer + (nint)map.RowPitch, px[1], 0, 8);
            }
            finally { ctx.Unmap(read, 0); }

            // B, G, R, A por píxel.
            Assert.Equal(new byte[] { 255, 255, 255, 255 }, px[0][0..4]);
            Assert.Equal(new byte[] { 0, 0, 0, 255 }, px[0][4..8]);
            Assert.All(px[1][0..3], v => Assert.InRange(v, (byte)126, (byte)130));
            Assert.Equal(new byte[] { 0, 0, 255, 255 }, px[1][4..8]);
        }
    }

    private static Texture2DDescription Desc(Format format, BindFlags bind) => new()
    {
        Width = 2,
        Height = 2,
        MipLevels = 1,
        ArraySize = 1,
        Format = format,
        SampleDescription = new SampleDescription(1, 0),
        Usage = ResourceUsage.Default,
        BindFlags = bind,
    };
}
