using OpenStreamMS.Services.Gamepad;

namespace OpenStreamMS.Tests;

/// <summary>
/// Mandos Xbox por Bluetooth: sus informes HID pasan a estado XInput para el mando virtual que
/// se entrega fuera de la consola. Formatos del driver HIDAPI de SDL.
/// </summary>
public class XboxBluetoothReportTests
{
    private const ushort A = 0x1000, B = 0x2000, X = 0x4000, Y = 0x8000;
    private const ushort Up = 0x0001, Down = 0x0002, Left = 0x0004, Right = 0x0008;
    private const ushort Start = 0x0010, Back = 0x0020, LeftThumb = 0x0040, RightThumb = 0x0080;
    private const ushort LeftShoulder = 0x0100, RightShoulder = 0x0200, Guide = 0x0400;

    /// <summary>Informe 0x01 en reposo (palancas en el centro) de <paramref name="length"/> bytes.</summary>
    private static byte[] State(int length = 17)
    {
        var d = new byte[length];
        d[0] = 0x01;
        for (int i = 1; i <= 7; i += 2) { d[i] = 0x00; d[i + 1] = 0x80; }
        return d;
    }

    [Fact]
    public void RestingPadIsCentred()
    {
        var r = new XboxBluetoothReport(0x0B20);
        r.Apply(State());
        Assert.Equal(new PadState(0, 0, 0, 0, 0, 0, 0), r.State);
    }

    [Fact]
    public void ButtonsOfNewerFirmware()
    {
        var r = new XboxBluetoothReport(0x0B20);
        var d = State();
        d[14] = 0x01 | 0x02 | 0x08 | 0x10 | 0x40 | 0x80;   // A B X Y LB RB
        d[15] = 0x04 | 0x08 | 0x10 | 0x20 | 0x40;          // Back Start Guide LS RS
        Assert.True(r.Apply(d));
        Assert.Equal(A | B | X | Y | LeftShoulder | RightShoulder | Back | Start | Guide | LeftThumb | RightThumb, r.State.Buttons);
    }

    [Fact]
    public void BackInByte16CountsOnlyWithoutShareButton()
    {
        var d = State();
        d[16] = 0x01;
        var oneS = new XboxBluetoothReport(0x0B20);
        oneS.Apply(d);
        Assert.Equal(Back, oneS.State.Buttons);

        var series = new XboxBluetoothReport(0x0B13);   // ahí es el botón Compartir
        series.Apply(d);
        Assert.Equal(0, series.State.Buttons);
    }

    [Fact]
    public void FirstFirmwareUses16BytesAndASeparateGuideReport()
    {
        var r = new XboxBluetoothReport(0x02E0);
        var d = State(16);
        d[14] = 0x04 | 0x40;   // X, Back
        d[15] = 0x02;          // RS
        r.Apply(d);
        Assert.Equal(X | Back | RightThumb, r.State.Buttons);

        Assert.True(r.Apply([0x02, 0x01]));
        Assert.Equal(X | Back | RightThumb | Guide, r.State.Buttons);
        r.Apply(d);   // el Guide sigue pulsado hasta su propio informe
        Assert.Equal(X | Back | RightThumb | Guide, r.State.Buttons);
        r.Apply([0x02, 0x00]);
        Assert.Equal(X | Back | RightThumb, r.State.Buttons);
    }

    [Fact]
    public void WithAGuideReportTheGuideBitOfByte15IsIgnored()
    {
        var r = new XboxBluetoothReport(0x0B20);
        r.Apply([0x02, 0x00]);
        var d = State();
        d[15] = 0x10;
        r.Apply(d);
        Assert.Equal(0, r.State.Buttons);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, Up)]
    [InlineData(2, Up | Right)]
    [InlineData(3, Right)]
    [InlineData(4, Right | Down)]
    [InlineData(5, Down)]
    [InlineData(6, Down | Left)]
    [InlineData(7, Left)]
    [InlineData(8, Left | Up)]
    public void HatIsTheDpad(int hat, int buttons)
    {
        var r = new XboxBluetoothReport(0x0B20);
        var d = State();
        d[13] = (byte)hat;
        r.Apply(d);
        Assert.Equal(buttons, r.State.Buttons);
    }

    [Fact]
    public void TriggersAndSticksUseTheirFullRange()
    {
        var r = new XboxBluetoothReport(0x0B20);
        var d = State();
        d[9] = 0xFF; d[10] = 0x03;    // LT 1023
        d[11] = 0x00; d[12] = 0x02;   // RT 512
        d[1] = 0x00; d[2] = 0x00;     // LX a la izquierda del todo
        d[3] = 0x00; d[4] = 0x00;     // LY arriba del todo
        d[5] = 0xFF; d[6] = 0xFF;     // RX a la derecha del todo
        d[7] = 0xFF; d[8] = 0xFF;     // RY abajo del todo
        r.Apply(d);
        Assert.Equal(255, r.State.LeftTrigger);
        Assert.Equal(128, r.State.RightTrigger);
        Assert.Equal(short.MinValue, r.State.ThumbLX);
        Assert.Equal(short.MaxValue, r.State.ThumbLY);
        Assert.Equal(short.MaxValue, r.State.ThumbRX);
        Assert.Equal(-short.MaxValue, r.State.ThumbRY);
    }

    [Fact]
    public void OtherReportsChangeNothing()
    {
        var r = new XboxBluetoothReport(0x0B20);
        Assert.False(r.Apply([0x04, 0x8D]));   // batería
        Assert.False(r.Apply([0x01, 0x00]));   // demasiado corto
        Assert.False(r.Apply([]));
    }

    [Fact]
    public void RumbleIsAPercentage() =>
        Assert.Equal(new byte[] { 0x03, 0x0F, 0x00, 0x00, 100, 50, 0xFF, 0x00, 0xEB }, XboxBluetoothReport.Rumble(255, 128));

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
