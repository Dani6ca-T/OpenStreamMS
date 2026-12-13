using OpenStreamMS.Services.Gamepad;

namespace OpenStreamMS.Tests;

/// <summary>
/// Mandos Xbox por Bluetooth fuera de la consola: se reconocen por su árbol de dispositivos, un
/// lector en la consola los lee por la interfaz XUSB de xinputhid y le pasa el estado al servicio.
/// Los bytes XUSB son los de un Series X|S emulado con una ESP32 (Windows 11 26300, 2026-12-13),
/// comparados con XInputGetState.
/// </summary>
public class XboxBluetoothTests
{
    private static byte[] Hex(string s) => Convert.FromHexString(s.Replace("-", ""));

    // ── XUSB ─────────────────────────────────────────────────────────────────

    [Fact]
    public void XusbInformationGivesVersionVendorAndProduct() =>
        Assert.Equal(((ushort)0x0103, (ushort)0x045E, (ushort)0x0B13),
                     XusbDevice.ParseInformation(Hex("03-01-01-01-00-00-00-00-5E-04-13-0B")));

    [Fact]
    public void XusbStateAtRestMatchesXInput()
    {
        var s = XusbDevice.ParseState(Hex("03-01-01-00-FF-35-01-00-00-00-13-00-00-00-00-00-00-FF-FF-00-80-FF-7F-00-00-00-00-00-00"));
        Assert.NotNull(s);
        Assert.True(s.Value.Connected);
        Assert.Equal(0x135u, s.Value.Packet);
        // Lo mismo que XInputGetState en la consola (la palanca derecha de la ESP32 no está centrada).
        Assert.Equal(new PadState(0, 0, 0, 0, -1, short.MinValue, short.MaxValue), s.Value.Pad);
    }

    [Fact]
    public void XusbStateCarriesButtonsAndSticks()
    {
        var a = XusbDevice.ParseState(Hex("03-01-01-00-FF-36-01-00-00-00-13-00-10-00-00-00-00-FF-FF-00-80-FF-7F-00-00-00-00-00-00"))!.Value;
        Assert.Equal(0x136u, a.Packet);
        Assert.Equal(0x1000, a.Pad.Buttons);   // A

        var stick = XusbDevice.ParseState(Hex("03-01-01-00-FF-3A-01-00-00-00-13-00-00-00-00-E4-7F-E1-FA-00-80-FF-7F-00-00-00-00-00-00"))!.Value;
        Assert.Equal(32740, stick.Pad.ThumbLX);
        Assert.Equal(-1311, stick.Pad.ThumbLY);
    }

    [Fact]
    public void XusbStateNotConnected()
    {
        var s = XusbDevice.ParseState(Hex("03-01-00-00-FF-35-01-00-00-00-13-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00"));
        Assert.False(s!.Value.Connected);
        Assert.Null(XusbDevice.ParseState(new byte[10]));
    }

    [Fact]
    public void XusbRequests()
    {
        Assert.Equal(new byte[] { 0x01, 0x01, 0x00 }, XusbDevice.StateRequest(0));
        // XInputSetState(40000, 20000) → 156 y 78; la ESP32 recibió 61 % y 30 %.
        Assert.Equal(new byte[] { 0x00, 0x00, 156, 78, 0x02 }, XusbDevice.RumbleRequest(156, 78));
    }

    // ── Tubería entre el lector y el servicio ────────────────────────────────

    [Fact]
    public void StateFramesRoundTrip()
    {
        var state = new PadState(0x1234, 10, 250, -32768, 32767, -1, 1);
        byte[] frame = XboxBluetoothWire.State(state);
        Assert.Equal(XboxBluetoothWire.StateSize, frame.Length);
        Assert.Equal(state, XboxBluetoothWire.ReadState(frame));
    }

    [Fact]
    public void GoneFrameHasNoState()
    {
        Assert.Equal(XboxBluetoothWire.StateSize, XboxBluetoothWire.Gone().Length);
        Assert.Null(XboxBluetoothWire.ReadState(XboxBluetoothWire.Gone()));
        Assert.Null(XboxBluetoothWire.ReadState(new byte[4]));
    }

    [Fact]
    public void RumbleFramesRoundTrip()
    {
        Assert.Equal(((byte)255, (byte)128), XboxBluetoothWire.ReadRumble(XboxBluetoothWire.Rumble(255, 128)));
        Assert.Null(XboxBluetoothWire.ReadRumble(XboxBluetoothWire.Gone()));
    }

    [Fact]
    public void ReadFrameWaitsForTheWholeFrameAndStopsAtTheEnd()
    {
        var bytes = XboxBluetoothWire.State(new PadState(0x1000, 0, 0, 0, 0, 0, 0));
        using var stream = new TrickleStream(bytes);
        var frame = new byte[XboxBluetoothWire.StateSize];
        Assert.True(XboxBluetoothWire.ReadFrame(stream, frame));
        Assert.Equal(bytes, frame);
        Assert.False(XboxBluetoothWire.ReadFrame(stream, frame));
    }

    /// <summary>Devuelve los datos de 3 en 3 bytes, como una tubería que llega a trozos.</summary>
    private sealed class TrickleStream(byte[] data) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 3));
    }

    // ── Reconocer el mando ───────────────────────────────────────────────────

    [Theory]
    [InlineData(@"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002045E_PID&0B05\8&3A1C0E2B&0&0000", 0x045E, 0x0B05)]
    // LE: id real de un Series X|S emulado (ESP32) en Windows 11 26300; Windows reescribe el de instancia.
    [InlineData(@"HID\{00001812-0000-1000-8000-00805F9B34FB}&DEV&VID_045E&PID_0B13&REV_0509&D4F575B39EFB&IG_00\C&88ACF48&0&0000", 0x045E, 0x0B13)]
    [InlineData(@"BTHLEDEVICE\{00001812-0000-1000-8000-00805F9B34FB}_DEV_VID&02045E_PID&0B13_REV&0509_D4F575B39EFB\B&241A59A9&0&001D", 0x045E, 0x0B13)]
    [InlineData(@"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0CE6\C&1D398597&3&0000", 0x054C, 0x0CE6)]
    public void VendorAndProductFromTheInstanceId(string id, int vendor, int product) =>
        Assert.Equal(((ushort)vendor, (ushort)product), XboxBluetooth.VendorProduct(id));

    [Fact]
    public void OwnImageNameIsTheDevicePathHidHideCompares()
    {
        // HidHide compara la lista blanca con la imagen del proceso: \Device\HarddiskVolumeN\…
        string? name = HidHide.OwnImageName();
        Assert.NotNull(name);
        Assert.StartsWith(@"\Device\", name);
        Assert.EndsWith(Environment.ProcessPath![2..], name, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void XInputHidIsDetectedAmongTheUpperFilters()
    {
        Assert.True(XboxBluetooth.HasXInputHid(["HidHide", "xinputhid"]));
        Assert.False(XboxBluetooth.HasXInputHid(["HidHide"]));
        Assert.False(XboxBluetooth.HasXInputHid([]));
    }

    // Árboles como los que deja Windows (xinputhid.inf: Bth_Bus, Btle_Bus y GIP_Hid).
    private const string ClassicCollection = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002045E_PID&0B05\B&1&0&0000";
    private const string ClassicService    = @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002045E_PID&0B05\A&1&0&E417D89795FA_C00000000";
    private const string LeCollection      = @"HID\{00001812-0000-1000-8000-00805F9B34FB}&DEV&VID_045E&PID_0B13&REV_0509&D4F575B39EFB&IG_00\9&2&0&0000";
    private const string LeService         = @"BTHLEDEVICE\{00001812-0000-1000-8000-00805F9B34FB}_DEV_VID&02045E_PID&0B13_REV&0509_D4F575B39EFB\8&3&0&001A";
    private const string LeDevice          = @"BTHLE\DEV_D4F575B39EFB\7&4&0&D4F575B39EFB";
    private const string GipCollection     = @"HID\VID_045E&PID_02FF&IG_00\9&5&0&0000";
    private const string GipComposite      = @"USB\VID_045E&PID_0B12\3039363431313739383236353531";
    private const string Radio             = @"USB\VID_8087&PID_0029\5&6&0&10";

    private static readonly Dictionary<string, string> Parents = new(StringComparer.OrdinalIgnoreCase)
    {
        [ClassicCollection] = ClassicService,
        [ClassicService]    = @"BTH\MS_BTHBRB\9&7&0&1",
        [@"BTH\MS_BTHBRB\9&7&0&1"] = Radio,
        [LeCollection]      = LeService,
        [LeService]         = LeDevice,
        [LeDevice]          = @"BTH\MS_BTHLE\9&8&0&1",
        [@"BTH\MS_BTHLE\9&8&0&1"] = Radio,
        [GipCollection]     = GipComposite,
    };

    private static string? XInputHidNode(string collection, params string[] withXInputHid) =>
        XboxBluetooth.XInputHidNode(collection, id => Parents.GetValueOrDefault(id),
            id => withXInputHid.Contains(id, StringComparer.OrdinalIgnoreCase) ? ["xinputhid"] : []);

    [Fact]
    public void OverClassicBluetoothXInputHidIsOnTheHidService() =>
        Assert.Equal(ClassicService, XInputHidNode(ClassicCollection, ClassicService));

    [Fact]
    public void OverBluetoothLeXInputHidIsOnTheHidService() =>
        Assert.Equal(LeService, XInputHidNode(LeCollection, LeService));

    [Fact]
    public void ByCableXInputHidIsOnTheCollection() =>
        Assert.Equal(GipCollection, XInputHidNode(GipCollection, GipCollection));

    [Fact]
    public void OtherBluetoothPadsHaveNoXInputHid() =>
        Assert.Null(XInputHidNode(ClassicCollection));

    [Fact]
    public void TheSearchStopsBeforeTheRadio()
    {
        Assert.Null(XInputHidNode(ClassicCollection, Radio, @"BTH\MS_BTHBRB\9&7&0&1"));
        Assert.Null(XInputHidNode(GipCollection, GipComposite));
    }
}
