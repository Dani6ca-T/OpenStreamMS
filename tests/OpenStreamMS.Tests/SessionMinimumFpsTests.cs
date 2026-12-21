using OpenStreamMS.Core.Api;
using OpenStreamMS.Services.Sunshine;
using System.Globalization;
using Xunit;

namespace OpenStreamMS.Tests;

/// <summary>Los fps mínimos de cada sesión se eligen desde el panel y van a su sunshine.conf (issue #120).</summary>
public sealed class SessionMinimumFpsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "osms-minfps-" + Guid.NewGuid().ToString("N"));
    private string Exe => Path.Combine(_dir, "sunshine.exe");
    private string Conf => Path.Combine(_dir, "config", "sunshine.conf");
    private string? Written => SunshineConfigurator.ReadConfigValue(Exe, SunshineConfigurator.MinimumFpsKey);

    public SessionMinimumFpsTests() => Directory.CreateDirectory(Path.Combine(_dir, "config"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Theory]
    [InlineData(0d, 0d)]
    [InlineData(1d, 1d)]
    [InlineData(23.976, 23.976)]
    [InlineData(1000d, 1000d)]
    [InlineData(-1d, null)]
    [InlineData(1001d, null)]
    [InlineData(double.NaN, null)]
    [InlineData(null, null)]
    public void OnlyTheRangeSunshineAcceptsIsValid(double? value, double? expected) =>
        Assert.Equal(expected, StreamSession.NormalizeMinimumFps(value));

    [Theory]
    [InlineData("1", 1d)]
    [InlineData("23.976", 23.976)]
    [InlineData("-5", 0d)]
    [InlineData("abc", 0d)]
    [InlineData("", 0d)]
    [InlineData(null, 0d)]
    public void MissingOrInvalidValueInSunshineConfIsAutomatic(string? value, double expected) =>
        Assert.Equal(expected, SunshineConfigurator.ParseMinimumFps(value));

    [Fact]
    public void ChosenValueReplacesTheOneInSunshineConf()
    {
        File.WriteAllLines(Conf, ["minimum_fps_target = 20"]);
        SunshineConfigurator.WriteConfig(Exe, new(StreamPort: 47989, MinimumFps: 1));
        Assert.Equal("1", Written);
    }

    [Fact]
    public void AutomaticGoesBackToTheSunshineDefault()
    {
        File.WriteAllLines(Conf, ["minimum_fps_target = 1"]);
        SunshineConfigurator.WriteConfig(Exe, new(StreamPort: 47989, MinimumFps: 0));
        Assert.Equal("0", Written);
    }

    [Fact]
    public void WithoutValueSunshineConfIsNotTouched()
    {
        File.WriteAllLines(Conf, ["minimum_fps_target = 1"]);
        SunshineConfigurator.WriteConfig(Exe, new(StreamPort: 47989));
        Assert.Equal("1", Written);
    }

    [Fact]
    public void DecimalsUseAPointInAnyWindowsLanguage()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("es-ES");
            Assert.Equal("23.976", SunshineConfigurator.FormatMinimumFps(23.976));
            Assert.Equal(23.976, SunshineConfigurator.ParseMinimumFps("23.976"));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }
}
