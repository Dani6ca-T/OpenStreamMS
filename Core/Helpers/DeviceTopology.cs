using OpenStreamMS.Services.Gamepad;
using OpenStreamMS.Services.Seats;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenStreamMS.Core.Helpers;

/// <summary>Teclado, ratón o mando físico conectado por USB o por Bluetooth.</summary>
public record InputDeviceInfo(string InstanceId, SeatDeviceKind Kind, string UsbPort, string Name);

/// <summary>
/// Ubica los dispositivos de entrada en su puerto USB físico. Los puestos asignan los
/// dispositivos por puerto (no por aparato): el puerto es la ruta de ubicación del nodo
/// USB del dispositivo, p. ej. <c>PCIROOT(0)#PCI(0801)#PCI(0003)#USBROOT(0)#USB(3)</c>.
/// <para>
/// Un aparato Bluetooth no tiene puerto propio: todos cuelgan de la radio, que es un único USB,
/// así que por puerto USB eran uno solo y no se podían repartir entre puestos y sesiones. Su
/// puerto es su dirección Bluetooth, <c>BLUETOOTH(E4:17:D8:97:95:FA)</c>, que no cambia aunque se
/// apague, se duerma o se vuelva a emparejar (ver <see cref="BluetoothPort"/>). El resto del
/// código lo trata como un puerto más.
/// </para>
/// </summary>
public static partial class DeviceTopology
{
    private const string MouseClass    = "{4d36e96f-e325-11ce-bfc1-08002be10318}";
    private const string KeyboardClass = "{4d36e96b-e325-11ce-bfc1-08002be10318}";
    private const int CM_GETIDLIST_FILTER_PRESENT = 0x100;
    private const int CM_GETIDLIST_FILTER_CLASS   = 0x200;

    /// <summary>
    /// Teclados, ratones, mandos y otros dispositivos USB externos, uno por puerto y tipo. Los
    /// ratones y mandos Bluetooth salen cada uno con su dirección como puerto.
    /// </summary>
    public static List<InputDeviceInfo> EnumerateInputDevices()
    {
        var result = new List<InputDeviceInfo>();
        void Add(IEnumerable<string> ids, SeatDeviceKind kind)
        {
            foreach (var id in ids)
            {
                if (Locate(id) is not { } device) continue;          // PS/2, RDP o virtual
                if (result.Any(d => d.Kind == kind && d.UsbPort == device.Port)) continue;
                result.Add(new InputDeviceInfo(id, kind, device.Port, device.Name));
            }
        }
        Add(GamepadSessionIsolation.Cm.DeviceIds(MouseClass, CM_GETIDLIST_FILTER_CLASS | CM_GETIDLIST_FILTER_PRESENT), SeatDeviceKind.Mouse);
        // Solo teclados de verdad: muchos aparatos (controladores RGB, teclas multimedia de
        // ratones…) se anuncian con una colección de teclado. Un teclado real expone una
        // interfaz USB "boot keyboard" (Class_03&SubClass_01&Prot_01).
        Add(GamepadSessionIsolation.Cm.DeviceIds(KeyboardClass, CM_GETIDLIST_FILTER_CLASS | CM_GETIDLIST_FILTER_PRESENT)
                .Where(IsBootKeyboard), SeatDeviceKind.Keyboard);
        Add(GamepadSessionIsolation.Cm.GameControllers(), SeatDeviceKind.Gamepad);
        // Un mando con teclado (el botón de captura de muchos mandos de terceros, que es un
        // teclado "boot" de verdad) salía dos veces con el mismo nombre: como mando y como
        // teclado. Es un solo aparato: se queda el mando, que al asignarlo se lleva todo el USB.
        var padPorts = result.Where(d => d.Kind == SeatDeviceKind.Gamepad).Select(d => d.UsbPort)
                             .ToHashSet(StringComparer.OrdinalIgnoreCase);
        result.RemoveAll(d => d.Kind is SeatDeviceKind.Keyboard or SeatDeviceKind.Mouse && padPorts.Contains(d.UsbPort));

        // El resto de USB externos, uno por puerto: los que ya salen como teclado, ratón o mando
        // no se repiten, y se dejan fuera hubs, radios Bluetooth y lo que va dentro del equipo
        // (controladores RGB, lectores de tarjetas internos…), que no tiene sentido dar a un puesto.
        var taken = result.Select(d => d.UsbPort).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var usb in GamepadSessionIsolation.Cm.DeviceIds("USB"))
        {
            if (usb.Contains("&MI_", StringComparison.OrdinalIgnoreCase) || usb.Contains("&IG_", StringComparison.OrdinalIgnoreCase) ||
                usb.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase)) continue;
            if (IsHubOrRadio(usb) || IsInternal(usb)) continue;
            var port = LocationPath(usb) ?? usb;
            if (!taken.Add(port)) continue;
            result.Add(new InputDeviceInfo(usb, SeatDeviceKind.Other, port, DisplayName(usb)));
        }
        return result;
    }

    /// <summary>
    /// Puerto y nombre del aparato al que pertenece un nodo: su dirección si es Bluetooth, o la
    /// ruta de ubicación de su USB. Null si no es ninguna de las dos cosas (PS/2, RDP, virtual).
    /// </summary>
    private static (string Port, string Name)? Locate(string instanceId)
    {
        if (BluetoothDeviceOf(instanceId) is { } bt) return (bt.Port, BluetoothName(bt, instanceId));
        if (UsbDeviceOf(instanceId) is not { } usb) return null;
        return (LocationPath(usb) ?? usb, DisplayName(usb));
    }

    private const string UsbHubClassGuid   = "{36fc9e60-c465-11cf-8056-444553540000}";   // clase USB (hubs y controladoras)
    private const string BluetoothClassGuid = "{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}";

    /// <summary>Hub USB o radio Bluetooth: darlos a un puesto arrastraría todo lo que cuelga de ellos.</summary>
    private static bool IsHubOrRadio(string usb)
    {
        var cls = GamepadSessionIsolation.Cm.ClassGuidOf(usb);
        if (string.Equals(cls, BluetoothClassGuid, StringComparison.OrdinalIgnoreCase)) return true;
        return string.Equals(cls, UsbHubClassGuid, StringComparison.OrdinalIgnoreCase) &&
               Strings(usb, CompatibleIds).Any(c => c.StartsWith(@"USB\Class_09", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// En ese puerto hay un hub USB o la radio Bluetooth. Puede pasar con un mando Bluetooth
    /// asignado antes de que tuvieran puerto propio (heredaban el de la radio): reservarlo para un
    /// puesto se llevaría todo lo que cuelga de ahí, con la radio todos los aparatos Bluetooth.
    /// </summary>
    public static bool IsHubOrRadioPort(string usbPort)
    {
        if (IsBluetoothPort(usbPort)) return false;
        lock (_portsLock)
        {
            // Caché de 2 s, como IsPortPresent: el panel lo pregunta por cada dispositivo asignado.
            if (_hubPortsAt < 0 || Environment.TickCount64 - _hubPortsAt > 2000)
            {
                _hubPorts = GamepadSessionIsolation.Cm.DeviceIds("USB")
                    .Where(id => !id.Contains("&MI_", StringComparison.OrdinalIgnoreCase) && IsHubOrRadio(id))
                    .Select(id => LocationPath(id) ?? id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                _hubPortsAt = Environment.TickCount64;
            }
            return _hubPorts.Contains(usbPort);
        }
    }

    private static HashSet<string> _hubPorts = new(StringComparer.OrdinalIgnoreCase);
    private static long _hubPortsAt = -1;

    /// <summary>
    /// Para el panel: hay un dispositivo asignable en ese puerto. El de la radio Bluetooth o el de
    /// un hub, asignados por una versión anterior, salen como desconectados: ya no les llega nada.
    /// </summary>
    public static bool IsAssignedDevicePresent(string usbPort) => IsPortPresent(usbPort) && !IsHubOrRadioPort(usbPort);

    /// <summary>Va dentro del equipo (DEVPKEY_Device_InLocalMachineContainer).</summary>
    private static bool IsInternal(string usb)
    {
        var key = InLocalMachineContainer;
        if (CM_Locate_DevNodeW(out int inst, usb, 0) != 0) return false;
        int size = 1;
        var buf = new byte[1];
        return CM_Get_DevNode_PropertyW(inst, ref key, out _, buf, ref size, 0) == 0 && buf[0] != 0;
    }

    private static readonly object _portsLock = new();
    private static HashSet<string> _presentPorts = new(StringComparer.OrdinalIgnoreCase);
    private static long _presentPortsAt = -1;
    private static HashSet<string> _presentBluetooth = new(StringComparer.OrdinalIgnoreCase);
    private static long _presentBluetoothAt = -1;

    /// <summary>
    /// Puertos USB con algo conectado ahora (caché de 2 s: el panel lo consulta a menudo). Un
    /// puerto asignado que no aparece es un dispositivo desenchufado, o un puerto que cambió de
    /// ruta (hub o dock distinto, otra ranura PCI): el puesto arrancaría sin él sin avisar.
    /// Un aparato Bluetooth está si Windows tiene alguna colección HID suya: emparejado y conocido
    /// (uno LE apagado puede seguir contando, porque Windows mantiene sus nodos).
    /// </summary>
    public static bool IsPortPresent(string usbPort)
    {
        lock (_portsLock)
        {
            if (IsBluetoothPort(usbPort))
            {
                if (_presentBluetoothAt < 0 || Environment.TickCount64 - _presentBluetoothAt > 2000)
                {
                    var ports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var id in GamepadSessionIsolation.Cm.DeviceIds("HID"))
                        if (BluetoothDeviceOf(id) is { } bt) ports.Add(bt.Port);
                    _presentBluetooth = ports;
                    _presentBluetoothAt = Environment.TickCount64;
                }
                return _presentBluetooth.Contains(usbPort);
            }
            if (_presentPortsAt < 0 || Environment.TickCount64 - _presentPortsAt > 2000)
            {
                _presentPorts = GamepadSessionIsolation.Cm.DeviceIds("USB")
                    .Where(id => !id.Contains("&MI_", StringComparison.OrdinalIgnoreCase))
                    .Select(id => LocationPath(id) ?? id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                _presentPortsAt = Environment.TickCount64;
            }
            return _presentPorts.Contains(usbPort);
        }
    }

    /// <summary>
    /// Puerto de cualquier nodo (colección HID, XUSB…): la dirección del aparato si es Bluetooth
    /// (<see cref="BluetoothPort"/>), si no la ruta de ubicación de su USB; null si no cuelga de ninguno.
    /// </summary>
    public static string? UsbPortOf(string instanceId) =>
        BluetoothDeviceOf(instanceId) is { } bt ? bt.Port
        : UsbDeviceOf(instanceId) is { } usb ? LocationPath(usb) ?? usb
        : null;

    /// <summary>
    /// Nodo del dispositivo USB físico (el compuesto, no sus interfaces) al que pertenece el
    /// nodo, o null si no cuelga de un USB. Un aparato Bluetooth no tiene USB propio: el de la
    /// radio es de todos los aparatos Bluetooth del PC (reciclarlo los desconectaría a todos).
    /// </summary>
    public static string? UsbDeviceRootOf(string instanceId) =>
        IsBluetooth(instanceId) ? null : UsbDeviceOf(instanceId);

    /// <summary>
    /// Raíz del aparato al que pertenece el nodo, de la que cuelga todo lo suyo: su nodo
    /// Bluetooth más alto (ver <see cref="BluetoothRootOf"/>) o, si no es Bluetooth, su USB.
    /// </summary>
    public static string? DeviceRootOf(string instanceId) =>
        BluetoothDeviceOf(instanceId)?.Root ?? UsbDeviceOf(instanceId);

    /// <summary>Instance id a partir de la ruta de interfaz (<c>\\?\HID#VID_..#..#{guid}</c>).</summary>
    public static string InstanceFromInterfacePath(string path)
    {
        var s = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
        int g = s.LastIndexOf("#{", StringComparison.Ordinal);
        if (g >= 0) s = s[..g];
        return s.Replace('#', '\\');
    }

    /// <summary>
    /// Primer antecesor que es un dispositivo USB (no una interfaz <c>&amp;MI_xx</c> de un
    /// compuesto): así un teclado con varias colecciones HID es un único puerto.
    /// Tampoco el <c>USB\..&amp;IG_xx</c> que xusb22 cuelga del XUSB de un mando Xbox 360: no
    /// tiene ruta de ubicación y, tomado como dispositivo, su colección HID (la que leen Steam
    /// y DirectInput) salía como otro puerto y se quedaba en la consola.
    /// </summary>
    private static string? UsbDeviceOf(string instanceId)
    {
        for (string? id = instanceId; id is not null; id = GamepadSessionIsolation.Cm.Parent(id))
        {
            if (!id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)) continue;
            if (id.Contains("&MI_", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("&IG_", StringComparison.OrdinalIgnoreCase)) continue;
            return id;
        }
        return null;
    }

    // ── Bluetooth ───────────────────────────────────────────────────────────
    //
    // Debajo de la radio, Windows enumera nodos por aparato y por servicio, y de ellos cuelgan
    // las colecciones HID que abren los juegos:
    //   Clásico:  radio → … → BTHENUM\{00001124…}_VID&…\7&26E1B50A&0&E417D89795FA_C00000000 (servicio HID)
    //                       → HID\{00001124…}_VID&…\… (colección)
    //   LE:       radio → BTH\MS_BTHLE\… → BTHLE\Dev_d4f575b39efb\… (aparato)
    //                   → BTHLEDevice\{00001812…}_Dev_VID&…_REV&…_d4f575b39efb\… (servicio HID)
    //                   → HID\{00001812…}…&Col01\… (colección)
    // El aparato son los nodos BTHENUM\, BTHLE\ y BTHLEDEVICE\ seguidos de la cadena; la dirección
    // va en sus ids. Por encima solo quedan la radio y sus enumeradores (BTH\MS_…), que son de todos.

    private const string BluetoothPortPrefix = "BLUETOOTH(";

    /// <summary>
    /// Aparato Bluetooth de un nodo: su nodo más alto por debajo de la radio y su dirección (12
    /// cifras hexadecimales en mayúsculas), o null si el id no la trae en una forma conocida.
    /// </summary>
    internal readonly record struct BluetoothDevice(string Root, string? Address)
    {
        /// <summary>Su puerto: la dirección o, si no se pudo leer, el propio nodo raíz (sigue siendo solo suyo).</summary>
        public string Port => Address is { } address ? BluetoothPort(address) : $"{BluetoothPortPrefix}{Root})";
    }

    /// <summary>Puerto de un aparato Bluetooth: <c>BLUETOOTH(E4:17:D8:97:95:FA)</c>.</summary>
    public static string BluetoothPort(string address) => $"{BluetoothPortPrefix}{FormatAddress(address)})";

    /// <summary>El puerto es de un aparato Bluetooth (ver <see cref="BluetoothPort"/>), no de un USB.</summary>
    public static bool IsBluetoothPort(string? port) =>
        port is not null && port.StartsWith(BluetoothPortPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>El nodo es de un aparato Bluetooth (mando, ratón…), no de la radio ni de un USB.</summary>
    public static bool IsBluetooth(string instanceId) => BluetoothDeviceOf(instanceId) is not null;

    /// <summary>
    /// Nodo más alto del aparato Bluetooth del que forma parte el nodo (por debajo de la radio y
    /// de sus enumeradores <c>BTH\MS_…</c>), o null si no es Bluetooth. Clásico: normalmente el
    /// servicio <c>BTHENUM\{…}</c>; LE: el aparato <c>BTHLE\Dev_…</c>, con todos sus servicios.
    /// </summary>
    public static string? BluetoothRootOf(string instanceId) => BluetoothDeviceOf(instanceId)?.Root;

    private static BluetoothDevice? BluetoothDeviceOf(string instanceId) =>
        FindBluetoothDevice(instanceId, GamepadSessionIsolation.Cm.Parent);

    /// <summary>
    /// Sube por el árbol desde el nodo: los nodos de aparato Bluetooth seguidos que encuentre son
    /// el aparato (el más alto es su raíz; la dirección, la del más cercano que la traiga). Se para
    /// al salir de ellos o en un nodo por encima del cual ya no puede haber un aparato Bluetooth.
    /// </summary>
    internal static BluetoothDevice? FindBluetoothDevice(string instanceId, Func<string, string?> parentOf)
    {
        string? root = null, address = null;
        for (string? id = instanceId; id is not null; id = parentOf(id))
        {
            if (IsBluetoothDeviceNode(id))
            {
                root = id;
                address ??= AddressIn(id);
            }
            else if (root is not null || EndsBluetoothSearch(id)) break;
        }
        return root is null ? null : new BluetoothDevice(root, address);
    }

    /// <summary>
    /// Nodo de un aparato Bluetooth (lo que enumera la radio por cada mando, ratón…):
    /// <c>BTHENUM\</c> (clásico), <c>BTHLE\</c> y <c>BTHLEDEVICE\</c> (LE). No los de la propia
    /// radio (<c>BTH\MS_…</c>) ni la radio, que es un USB.
    /// </summary>
    private static bool IsBluetoothDeviceNode(string id) =>
        id.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith(@"BTHLE\", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith(@"BTHLEDEVICE\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Por encima de estos nodos no puede haber un aparato Bluetooth: la radio (un USB, o un bus
    /// del equipo en algunos portátiles), sus enumeradores y la raíz. Corta la subida de un nodo
    /// que no es Bluetooth (un mando USB, uno virtual) en su primer antecesor de bus.
    /// </summary>
    private static bool EndsBluetoothSearch(string id) =>
        id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith(@"BTH\", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith(@"ACPI\", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith(@"HTREE\", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>BTHENUM\DEV_E417D89795FA\…</c> y <c>BTHLE\Dev_d4f575b39efb\…</c>: el aparato.</summary>
    [GeneratedRegex(@"^BTH(?:ENUM|LE)\\DEV_([0-9A-F]{12})\\", RegexOptions.IgnoreCase)]
    private static partial Regex DeviceNodeAddressRegex();

    /// <summary>
    /// <c>BTHLEDevice\{00001812…}_Dev_VID&amp;021915_PID&amp;eeee_REV&amp;0001_d4f575b39efb\…</c>: un
    /// servicio GATT (el HID de un mando LE). La dirección cierra la primera parte del id.
    /// </summary>
    [GeneratedRegex(@"^BTHLEDEVICE\\[^\\]*_([0-9A-F]{12})\\", RegexOptions.IgnoreCase)]
    private static partial Regex LeServiceAddressRegex();

    /// <summary>
    /// <c>BTHENUM\{00001124…}_VID&amp;0002045E_PID&amp;02E0\7&amp;26E1B50A&amp;0&amp;E417D89795FA_C00000000</c>:
    /// un servicio clásico (el HID de un mando). La dirección va al final, antes de <c>_C…</c>.
    /// </summary>
    [GeneratedRegex(@"^BTHENUM\\[^\\]+\\(?:[^\\]*&)?([0-9A-F]{12})_C[0-9A-F]+$", RegexOptions.IgnoreCase)]
    private static partial Regex ClassicServiceAddressRegex();

    /// <summary>Dirección Bluetooth que trae el id de un nodo de aparato, en mayúsculas, o null.</summary>
    internal static string? AddressIn(string instanceId)
    {
        var m = DeviceNodeAddressRegex().Match(instanceId);
        if (!m.Success) m = LeServiceAddressRegex().Match(instanceId);
        if (!m.Success) m = ClassicServiceAddressRegex().Match(instanceId);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    /// <summary><c>E417D89795FA</c> → <c>E4:17:D8:97:95:FA</c>.</summary>
    internal static string FormatAddress(string address) =>
        string.Join(':', Enumerable.Range(0, address.Length / 2).Select(i => address.Substring(i * 2, 2)));

    /// <summary>
    /// Nombre de un aparato Bluetooth: el de su nodo de aparato (<c>BTHENUM\DEV_…</c> o
    /// <c>BTHLE\Dev_…</c>, el que enseña Windows en Bluetooth y dispositivos) o, si no, el que da
    /// el propio aparato. Lleva el final de la dirección: dos mandos iguales se distinguen.
    /// </summary>
    private static string BluetoothName(BluetoothDevice device, string instanceId)
    {
        string? name = null;
        if (device.Address is { } address)
            foreach (var enumerator in new[] { "BTHENUM", "BTHLE" })
            {
                string prefix = $@"{enumerator}\DEV_{address}\";
                var node = GamepadSessionIsolation.Cm.DeviceIds(enumerator)
                    .FirstOrDefault(id => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (node is not null && NameOf(node) is { } found) { name = found; break; }
            }
        name ??= Strings(instanceId, BusReportedDesc).FirstOrDefault() ?? NameOf(device.Root);
        string where = device.Address is { } a ? $"Bluetooth {FormatAddress(a)[^5..]}" : "Bluetooth";
        return name is null ? where : $"{name} ({where})";
    }

    private static string? NameOf(string instanceId) =>
        Strings(instanceId, FriendlyName).FirstOrDefault() ?? Strings(instanceId, DeviceDesc).FirstOrDefault();

    // ── Propiedades de dispositivo ──────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY { public Guid fmtid; public uint pid; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out int devInst, string deviceId, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(int devInst, ref DEVPROPKEY key, out uint type, byte[]? buffer, ref int size, int flags);

    private static readonly Guid DeviceProps = new("a45c254e-df1c-4efd-8020-67d146a850e0");
    private static DEVPROPKEY LocationPaths  => new() { fmtid = DeviceProps, pid = 37 };
    private static DEVPROPKEY FriendlyName   => new() { fmtid = DeviceProps, pid = 14 };
    private static DEVPROPKEY DeviceDesc     => new() { fmtid = DeviceProps, pid = 2 };
    private static DEVPROPKEY BusReportedDesc => new() { fmtid = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), pid = 4 };

    private static DEVPROPKEY CompatibleIds => new() { fmtid = DeviceProps, pid = 4 };
    private static DEVPROPKEY InLocalMachineContainer => new() { fmtid = new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), pid = 4 };

    /// <summary>La colección de teclado cuelga de una interfaz USB de teclado "boot".</summary>
    private static bool IsBootKeyboard(string keyboardInstance) =>
        GamepadSessionIsolation.Cm.Parent(keyboardInstance) is { } parent &&
        Strings(parent, CompatibleIds).Any(c => c.Contains("Class_03&SubClass_01&Prot_01", StringComparison.OrdinalIgnoreCase));

    private static string? LocationPath(string instanceId) => Strings(instanceId, LocationPaths).FirstOrDefault();

    private static string DisplayName(string usbInstance) =>
        Strings(usbInstance, BusReportedDesc).FirstOrDefault()
        ?? Strings(usbInstance, FriendlyName).FirstOrDefault()
        ?? Strings(usbInstance, DeviceDesc).FirstOrDefault()
        ?? usbInstance;

    private static string[] Strings(string instanceId, DEVPROPKEY key)
    {
        if (CM_Locate_DevNodeW(out int inst, instanceId, 0) != 0) return [];
        int size = 0;
        CM_Get_DevNode_PropertyW(inst, ref key, out _, null, ref size, 0);
        if (size <= 2) return [];
        var buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(inst, ref key, out _, buf, ref size, 0) != 0) return [];
        return Encoding.Unicode.GetString(buf, 0, size).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }
}
