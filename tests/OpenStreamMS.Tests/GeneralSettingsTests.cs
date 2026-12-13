using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenStreamMS.Core.Api;
using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services.Metrics;

namespace OpenStreamMS.Tests;

/// <summary>Ajustes → General: medir el uso e icono de bandeja (en la consola, o también en sesiones y puestos).</summary>
public class GeneralSettingsTests
{
    [Fact]
    public void A_config_from_an_older_version_keeps_everything_on()
    {
        var cfg = JsonSerializer.Deserialize<ServiceConfig>("""{ "ApiPort": 5000, "LogLevel": "Error" }""")!;

        Assert.True(cfg.UsageMonitoring);
        Assert.True(cfg.TrayIcon);
        Assert.True(cfg.TrayIconInSessions);
        Assert.Equal("all", cfg.TrayIconMode);
    }

    [Theory]
    [InlineData(true, true, "all")]
    [InlineData(true, false, "console")]
    [InlineData(false, true, "off")]
    [InlineData(false, false, "off")]
    public void Tray_mode_follows_both_switches(bool icon, bool inSessions, string mode)
    {
        var cfg = new ServiceConfig { TrayIcon = icon, TrayIconInSessions = inSessions };
        Assert.Equal(mode, cfg.TrayIconMode);
    }

    [Theory]
    [InlineData("all", true, true)]
    [InlineData("all", false, true)]
    [InlineData("console", true, true)]
    [InlineData("console", false, false)]
    [InlineData("off", true, false)]
    [InlineData("off", false, false)]
    [InlineData("", false, true)]          // sin dato (servicio de una versión anterior): como siempre
    public void Icon_is_shown_where_the_mode_says(string mode, bool inConsole, bool shown) =>
        Assert.Equal(shown, ServiceConfig.TrayIconWanted(mode, inConsole));

    [Fact]
    public void With_monitoring_off_nothing_is_measured()
    {
        var cfg = new ServiceConfig { UsageMonitoring = false };
        using var metrics = new SystemMetrics(null!, cfg);   // apagado no llega a mirar las sesiones

        var m = metrics.Get();

        Assert.False(m.Enabled);
        Assert.Null(m.Cpu);
        Assert.Null(m.Gpu);
        Assert.Empty(m.Sessions);
    }

    record Settings(string LogLevel, bool UsageMonitoring, bool TrayIcon, bool TrayIconInSessions);

    [Fact]
    public async Task Panel_reads_and_changes_usage_monitoring()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var cfg = new ServiceConfig();
        builder.Services.AddSingleton(cfg);
        builder.Services.AddSingleton(new PanelListenAddress("http://127.0.0.1:5000"));   // la usa /panel-access
        await using var app = builder.Build();
        app.MapSettingsApi();
        await app.StartAsync();
        var client = app.GetTestClient();

        var st = await client.GetFromJsonAsync<Settings>("/api/settings");
        Assert.True(st!.UsageMonitoring);
        Assert.True(st.TrayIcon);
        Assert.True(st.TrayIconInSessions);

        // Solo lo que se manda cambia (aquí nada del icono: eso escribe en el registro del equipo).
        var res = await client.PutAsJsonAsync("/api/settings/general", new { usageMonitoring = false });
        res.EnsureSuccessStatusCode();
        st = await res.Content.ReadFromJsonAsync<Settings>();
        Assert.False(st!.UsageMonitoring);
        Assert.True(st.TrayIcon);
        Assert.True(st.TrayIconInSessions);
        Assert.False(cfg.UsageMonitoring);

        st = await client.GetFromJsonAsync<Settings>("/api/settings");
        Assert.False(st!.UsageMonitoring);
    }
}
