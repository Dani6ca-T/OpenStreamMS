using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services.Gamepad;

namespace OpenStreamMS.Tests;

/// <summary>
/// Mandos Bluetooth: cada uno tiene su dirección como puerto, en vez del USB de la radio, que es
/// de todos los aparatos Bluetooth del PC. Árbol de dispositivos simulado con ids reales.
/// </summary>
public class BluetoothDeviceTopologyTests
{
    // Clásico: id del issue #8857 de RetroArch (mando Bluetooth que se anuncia como un Xbox 360),
    // con su dirección E417D89795FA.
    private const string ClassicService = @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002045E_PID&02E0\7&26E1B50A&0&E417D89795FA_C00000000";
    private const string ClassicPad     = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002045E_PID&02E0\8&3A1C0E2B&0&0000";
    // LE: ids de un registro de Kernel-PnP (aparato HID por Bluetooth LE, dirección d4f575b39efb).
    private const string LeEnumerator = @"BTH\MS_BTHLE\6&1D2F3E4A&0&2";
    private const string LeDevice     = @"BTHLE\Dev_d4f575b39efb\7&34974384&0&d4f575b39efb";
    private const string LeHidService = @"BTHLEDevice\{00001812-0000-1000-8000-00805f9b34fb}_Dev_VID&021915_PID&eeee_REV&0001_d4f575b39efb\8&b95d70&1&0014";
    // La colección no repite la forma del servicio: Windows la reescribe con &Dev&VID_…&PID_…&dirección.
    private const string LePad        = @"HID\{00001812-0000-1000-8000-00805f9b34fb}&Dev&VID_1915&PID_eeee&REV_0001&d4f575b39efb&Col01\9&2B1A3C4D&0&0000";
    // La radio (un USB) y lo que no es Bluetooth: un mando con cable y uno virtual de ViGEmBus.
    private const string RootHub     = @"USB\ROOT_HUB30\4&1B2C3D4E&0&0";
    private const string Radio       = @"USB\VID_8087&PID_0033\5&2E5D7A5F&0&10";
    private const string UsbPad      = @"USB\VID_045E&PID_028E\1234ABCD";
    private const string UsbPadHid   = @"HID\VID_045E&PID_028E&IG_00\7&1A2B3C4D&0&0000";
    private const string ViGEmBus    = @"ROOT\SYSTEM\0001";
    private const string ViGEmPad    = @"USB\VID_045E&PID_028E\01";
    private const string ViGEmPadHid = @"HID\VID_045E&PID_028E&IG_00\8&5E6F7A8B&0&0000";

    private static readonly Dictionary<string, string> Parents = new(StringComparer.OrdinalIgnoreCase)
    {
        [ClassicPad]     = ClassicService,
        [ClassicService] = Radio,
        [LePad]          = LeHidService,
        [LeHidService]   = LeDevice,
        [LeDevice]       = LeEnumerator,
        [LeEnumerator]   = Radio,
        [Radio]          = RootHub,
        [UsbPadHid]      = UsbPad,
        [UsbPad]         = RootHub,
        [ViGEmPadHid]    = ViGEmPad,
        [ViGEmPad]       = ViGEmBus,
    };

    private static string? ParentOf(string id) => Parents.TryGetValue(id, out var parent) ? parent : null;

    [Theory]
    [InlineData(ClassicPad, ClassicService, "E417D89795FA")]   // clásico: el servicio HID es la raíz
    [InlineData(ClassicService, ClassicService, "E417D89795FA")]
    [InlineData(LePad, LeDevice, "D4F575B39EFB")]              // LE: el aparato, con todos sus servicios GATT
    [InlineData(LeHidService, LeDevice, "D4F575B39EFB")]
    [InlineData(LeDevice, LeDevice, "D4F575B39EFB")]
    public void BluetoothNodesBelongToTheirDeviceNotToTheRadio(string instanceId, string root, string address)
    {
        var device = Assert.IsType<DeviceTopology.BluetoothDevice>(DeviceTopology.FindBluetoothDevice(instanceId, ParentOf));
        Assert.Equal(root, device.Root);
        Assert.Equal(address, device.Address);
    }

    [Theory]
    [InlineData(Radio)]          // la radio es un USB: es de todos los aparatos Bluetooth
    [InlineData(LeEnumerator)]   // enumerador de la propia radio
    [InlineData(UsbPad)]
    [InlineData(UsbPadHid)]
    [InlineData(ViGEmPad)]
    [InlineData(ViGEmPadHid)]
    public void OtherNodesAreNotBluetooth(string instanceId) =>
        Assert.Null(DeviceTopology.FindBluetoothDevice(instanceId, ParentOf));

    [Fact]
    public void TwoPadsOnTheSameRadioGetTheirOwnPort()
    {
        var classic = DeviceTopology.FindBluetoothDevice(ClassicPad, ParentOf)!.Value.Port;
        var le = DeviceTopology.FindBluetoothDevice(LePad, ParentOf)!.Value.Port;
        Assert.Equal("BLUETOOTH(E4:17:D8:97:95:FA)", classic);
        Assert.Equal("BLUETOOTH(D4:F5:75:B3:9E:FB)", le);
        Assert.True(DeviceTopology.IsBluetoothPort(classic));
        Assert.True(DeviceTopology.IsBluetoothPort(le));
    }

    [Fact]
    public void WithoutAKnownAddressTheRootIsThePort()
    {
        // Un servicio con un id de forma desconocida: sigue siendo un puerto solo suyo, no el de la radio.
        const string service = @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002045E_PID&02E0\7&26E1B50A&0&0000";
        const string pad = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002045E_PID&02E0\8&11111111&0&0000";
        var parents = new Dictionary<string, string> { [pad] = service, [service] = Radio };
        var device = Assert.IsType<DeviceTopology.BluetoothDevice>(
            DeviceTopology.FindBluetoothDevice(pad, id => parents.TryGetValue(id, out var p) ? p : null));
        Assert.Equal(service, device.Root);
        Assert.Null(device.Address);
        Assert.Equal($"BLUETOOTH({service})", device.Port);
        Assert.True(DeviceTopology.IsBluetoothPort(device.Port));
    }

    [Theory]
    [InlineData(@"PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(3)")]
    [InlineData(@"USB\VID_045E&PID_028E\1234ABCD")]
    [InlineData("")]
    [InlineData(null)]
    public void UsbPortsAreNotBluetooth(string? port) => Assert.False(DeviceTopology.IsBluetoothPort(port));

    [Theory]
    [InlineData(@"BTHENUM\DEV_E417D89795FA\8&1A2B3C4D&0&BLUETOOTHDEVICE_E417D89795FA", "E417D89795FA")]
    [InlineData(@"BTHLE\Dev_d4f575b39efb\7&34974384&0&d4f575b39efb", "D4F575B39EFB")]
    [InlineData(LeHidService, "D4F575B39EFB")]
    [InlineData(ClassicService, "E417D89795FA")]
    [InlineData(@"BTHENUM\{0000110b-0000-1000-8000-00805f9b34fb}_LOCALMFG&0045\7&2ccd3e13&0&FC58FAC339D6_C00000000", "FC58FAC339D6")]
    // La última parte de un GUID también tiene 12 cifras hexadecimales: no es una dirección.
    [InlineData(@"BTHLEDevice\{00001812-0000-1000-8000-00805f9b34fb}\8&b95d70&1&0014", null)]
    [InlineData(@"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002045E_PID&02E0\7&26E1B50A&0&0000", null)]
    // Una colección HID trae la dirección (LE) pero no es un nodo de aparato: decide su padre.
    [InlineData(LePad, null)]
    public void AddressIsReadOnlyFromKnownDeviceNodeIds(string instanceId, string? address) =>
        Assert.Equal(address, DeviceTopology.AddressIn(instanceId));

    // DualSense por Bluetooth clásico en Windows 11 (ids reales, dirección AC361B0E0201): la radio
    // es un USB compuesto (Realtek 13D3:3602) y el servicio HID cuelga de su enumerador BTH\MS_BTHBRB.
    private const string DualSensePad       = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0CE6\C&1D398597&3&0000";
    private const string DualSenseService   = @"BTHENUM\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002054c_PID&0ce6\b&63b6b4e&0&AC361B0E0201_C00000000";
    private const string ClassicEnumerator  = @"BTH\MS_BTHBRB\a&352eeb07&0&1";
    private const string CompositeRadio     = @"USB\VID_13D3&PID_3602&MI_00\9&2434504c&0&0000";

    // Ids de hardware de esa colección tal como los da Windows; no trae ids compatibles.
    private static readonly string[] DualSenseHardwareIds =
    [
        @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002054c_PID&0ce6",
        @"HID\{00001124-0000-1000-8000-00805f9b34fb}_LOCALMFG&0046",
        @"HID\VID_054C&UP:0001_U:0005",
        "HID_DEVICE_SYSTEM_GAME",
        "HID_DEVICE_UP:0001_U:0005",
        "HID_DEVICE",
    ];

    [Fact]
    public void DualSenseOverBluetoothIsItsOwnPort()
    {
        var parents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [DualSensePad]      = DualSenseService,
            [DualSenseService]  = ClassicEnumerator,
            [ClassicEnumerator] = CompositeRadio,
        };
        var device = Assert.IsType<DeviceTopology.BluetoothDevice>(
            DeviceTopology.FindBluetoothDevice(DualSensePad, id => parents.TryGetValue(id, out var p) ? p : null));
        Assert.Equal(DualSenseService, device.Root);
        Assert.Equal("AC361B0E0201", device.Address);
        Assert.Equal("BLUETOOTH(AC:36:1B:0E:02:01)", device.Port);
    }

    [Fact]
    public void DualSenseCollectionIsAGameController() =>
        // HID_DEVICE_SYSTEM_GAME va entre los ids de hardware: mirando solo los compatibles
        // (vacíos) el mando no salía en "Hardware no asignado".
        Assert.True(GamepadSessionIsolation.Cm.IsGameCollection(DualSenseHardwareIds));

    [Theory]
    [InlineData(@"HID\VID_046D&PID_C547&MI_00", "HID_DEVICE_SYSTEM_MOUSE", "HID_DEVICE_UP:0001_U:0002", "HID_DEVICE")]
    [InlineData(@"HID\VID_046D&PID_C547&MI_01&Col01", "HID_DEVICE_SYSTEM_KEYBOARD", "HID_DEVICE_UP:0001_U:0006", "HID_DEVICE")]
    [InlineData(@"HID\VID_054C&PID_0CE6&MI_03", "HID_DEVICE_UP:000C_U:0001", "HID_DEVICE")]
    public void OtherCollectionsAreNotGameControllers(params string[] ids) =>
        Assert.False(GamepadSessionIsolation.Cm.IsGameCollection(ids));

    [Theory]
    [InlineData("E417D89795FA", "E4:17:D8:97:95:FA")]
    [InlineData("D4F575B39EFB", "D4:F5:75:B3:9E:FB")]
    public void AddressIsShownWithColons(string address, string formatted) =>
        Assert.Equal(formatted, DeviceTopology.FormatAddress(address));
}
