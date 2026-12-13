using System.Text.Json;
using OpenStreamMS.Core.Api;
using OpenStreamMS.Services.Seats;
using Xunit;

namespace OpenStreamMS.Tests;

/// <summary>Los mandos físicos asignados a una sesión se guardan en sessions.json y sobreviven a un reinicio del servicio.</summary>
public sealed class SessionGamepadPersistenceTests
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private static StreamSessionService.SessionData Data(List<SeatDevice>? gamepads) => new(
        Guid.NewGuid(), "Sala", "usuario", "", "x", @"C:\Sunshine\sunshine.exe",
        RdpBackground: false, VddEnabled: false, RdpWidth: 1920, RdpHeight: 1080,
        Enabled: true, CreatedAt: new DateTime(2026, 12, 13, 0, 0, 0, DateTimeKind.Utc),
        Gamepads: gamepads);

    [Fact]
    public void AssignedGamepadsRoundTrip()
    {
        var json = JsonSerializer.Serialize(Data(
        [
            new SeatDevice { Kind = SeatDeviceKind.Gamepad, UsbPort = "PCIROOT(0)#PCI(0801)#PCI(0003)#USBROOT(0)#USB(2)", Label = "Xbox Controller (USB 2)" },
            new SeatDevice { Kind = SeatDeviceKind.Gamepad, UsbPort = "BLUETOOTH(B0:A7:32:F2:F5:66)", Label = "Xbox Wireless Controller (Bluetooth F5:66)" },
        ]), Options);

        var pads = JsonSerializer.Deserialize<StreamSessionService.SessionData>(json)!.Gamepads;

        Assert.NotNull(pads);
        Assert.Equal(2, pads.Count);
        Assert.All(pads, p => Assert.Equal(SeatDeviceKind.Gamepad, p.Kind));
        Assert.Equal("PCIROOT(0)#PCI(0801)#PCI(0003)#USBROOT(0)#USB(2)", pads[0].UsbPort);
        Assert.Equal("BLUETOOTH(B0:A7:32:F2:F5:66)", pads[1].UsbPort);
        Assert.Equal("Xbox Wireless Controller (Bluetooth F5:66)", pads[1].Label);
    }

    [Fact]
    public void FilesFromOlderVersionsHaveNoGamepads()
    {
        var json = JsonSerializer.Serialize(Data(null), Options);
        using (var doc = JsonDocument.Parse(json))
        {
            // Fichero de una versión anterior: sin la propiedad.
            var props = doc.RootElement.EnumerateObject().Where(p => p.Name != "Gamepads")
                .ToDictionary(p => p.Name, p => p.Value.Clone());
            json = JsonSerializer.Serialize(props);
        }

        Assert.Null(JsonSerializer.Deserialize<StreamSessionService.SessionData>(json)!.Gamepads);
    }
}
