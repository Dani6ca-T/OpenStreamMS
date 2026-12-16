using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using OpenStreamMS.Services.Seats;
using Xunit;

namespace OpenStreamMS.Tests;

/// <summary>
/// VirtualDisplay.OsmsConsoleDisplay habla con el driver Native\ConsoleDisplay: tamaños, códigos y
/// límites tienen que coincidir con ConsoleDisplayIoctl.h.
/// </summary>
public class ConsoleDisplayContractTests
{
    private static readonly string Header = File.ReadAllText(FindHeader());

    private static string FindHeader()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "Native", "ConsoleDisplay", "ConsoleDisplayIoctl.h");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("No se encuentra Native/ConsoleDisplay/ConsoleDisplayIoctl.h");
    }

    private static uint Define(string name)
    {
        var m = Regex.Match(Header, $@"#define\s+{name}\s+(?:OSMS_CD_CTL\()?(0x[0-9A-Fa-f]+|\d+)");
        Assert.True(m.Success, $"{name} no está en ConsoleDisplayIoctl.h");
        var v = m.Groups[1].Value;
        return v.StartsWith("0x") ? Convert.ToUInt32(v[2..], 16) : uint.Parse(v);
    }

    [Fact]
    public void StructSizesMatchTheHeader()
    {
        // static_assert del .h: 20 y 16 bytes.
        Assert.Equal(20, Marshal.SizeOf<VirtualDisplay.OsmsConsoleDisplay.AddIn>());
        Assert.Equal(16, Marshal.SizeOf<VirtualDisplay.OsmsConsoleDisplay.AddOut>());
        Assert.Contains("sizeof(OSMS_CD_ADD_IN) == 20", Header);
        Assert.Contains("sizeof(OSMS_CD_ADD_OUT) == 16", Header);
    }

    [Fact]
    public void InterfaceGuidMatchesTheHeader()
    {
        var m = Regex.Match(Header, @"// \{([0-9A-Fa-f-]{36})\}\s*#ifdef DEFINE_GUID");
        Assert.True(m.Success);
        Assert.Equal(Guid.Parse(m.Groups[1].Value), VirtualDisplay.OsmsConsoleDisplay.Interface);
    }

    [Fact]
    public void LimitsAndVersionMatchTheHeader()
    {
        Assert.Equal(VirtualDisplay.OsmsConsoleDisplay.Version, Define("OSMS_CD_VERSION"));
        Assert.Equal((uint)VirtualDisplay.OsmsConsoleDisplay.MinSide, Define("OSMS_CD_MIN_SIDE"));
        Assert.Equal((uint)VirtualDisplay.OsmsConsoleDisplay.MaxSide, Define("OSMS_CD_MAX_SIDE"));
        Assert.Equal((uint)VirtualDisplay.OsmsConsoleDisplay.MinHz, Define("OSMS_CD_MIN_HZ"));
        Assert.Equal((uint)VirtualDisplay.OsmsConsoleDisplay.MaxHz, Define("OSMS_CD_MAX_HZ"));
        // Códigos de función que usa VirtualDisplay (ADD 0x900, REMOVE 0x901, PING 0x902).
        Assert.Equal(0x900u, Define("IOCTL_OSMS_CD_ADD"));
        Assert.Equal(0x901u, Define("IOCTL_OSMS_CD_REMOVE"));
        Assert.Equal(0x902u, Define("IOCTL_OSMS_CD_PING"));
    }

    [Theory]
    [InlineData(1280, 1440, 240, 1280u, 1440u, 240u)]   // mitad de un 2560x1440 a 240 Hz
    [InlineData(960, 540, 60, 960u, 540u, 60u)]          // cuarto de 1920x1080
    [InlineData(100, 9000, 0, 320u, 8192u, 60u)]         // fuera de límites; 0 Hz = 60
    [InlineData(3840, 2160, 1000, 3840u, 2160u, 500u)]
    public void RequestStaysWithinTheDriverLimits(int w, int h, int hz, uint ew, uint eh, uint ehz)
    {
        var r = VirtualDisplay.OsmsConsoleDisplay.Request(w, h, hz);
        Assert.Equal(1u, r.Version);
        Assert.Equal(ew, r.Width);
        Assert.Equal(eh, r.Height);
        Assert.Equal(ehz, r.RefreshHz);
        Assert.InRange(r.WatchdogMs, 1000u, 60000u);
    }
}
