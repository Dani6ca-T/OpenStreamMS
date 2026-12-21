using OpenStreamMS.Services.Localization;
using OpenStreamMS.Services.Session;
using Xunit;

namespace OpenStreamMS.Tests;

/// <summary>
/// Si el arranque quita RemoteIdd de RDP-Tcp (RDP-Tcp no escucha con su proveedor: en Windows
/// cliente, lo que permite varias sesiones no deja cargar proveedores que no son de Microsoft,
/// issue #80), el panel y el diagnóstico tienen que poder decir por qué después de reiniciar.
/// </summary>
public sealed class RemoteIddOffTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "osms-riddoff-" + Guid.NewGuid().ToString("N"));
    private string Off => Path.Combine(_dir, "remoteidd-off.json");
    private string Install => Path.Combine(_dir, "remoteidd-install.json");

    public RemoteIddOffTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Install, "{}");
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void ReasonIsReadBackWhileRemoteIddIsOutOfRdpTcp()
    {
        RdpWrapperManager.WriteRemoteIddOff(Off, "rdpTcpNotListening");
        Assert.Equal("rdpTcpNotListening", RdpWrapperManager.ReadRemoteIddOff(Off, Install, remoteIddActive: false));
    }

    [Fact]
    public void NoReasonWhenRemoteIddIsBackInRdpTcp()
    {
        // Una actualización lo reinstala: se está probando otra vez, no está desactivado.
        RdpWrapperManager.WriteRemoteIddOff(Off, "rdpTcpNotListening");
        Assert.Null(RdpWrapperManager.ReadRemoteIddOff(Off, Install, remoteIddActive: true));
    }

    [Fact]
    public void NoReasonWhenRemoteIddIsUninstalled()
    {
        RdpWrapperManager.WriteRemoteIddOff(Off, "rdpTcpNotListening");
        File.Delete(Install);
        Assert.Null(RdpWrapperManager.ReadRemoteIddOff(Off, Install, remoteIddActive: false));
    }

    [Fact]
    public void NoReasonWithoutFileOrWithBrokenFile()
    {
        Assert.Null(RdpWrapperManager.ReadRemoteIddOff(Off, Install, remoteIddActive: false));
        File.WriteAllText(Off, "{not json");
        Assert.Null(RdpWrapperManager.ReadRemoteIddOff(Off, Install, remoteIddActive: false));
    }

    [Theory]
    [InlineData("rdpTcpNotListening")]
    [InlineData("notLoaded")]
    [InlineData("singleSession")]
    public void EveryReasonHasTextInThePanelLanguage(string reason)
    {
        foreach (var lang in new[] { "en", "es", "zh", "zh_TW", "pt_BR", "de", "ja" })
        {
            using var _ = RequestCulture.Set(lang);
            var reasonText = BackendText.GetForCulture(lang, "rdpwrap." + reason);
            var text = RdpWrapperManager.RemoteIddOffText(reason);
            Assert.DoesNotContain("rdpwrap.", text);
            Assert.Contains(reasonText, text);
            Assert.StartsWith(BackendText.GetForCulture(lang, "rdpwrap.remoteIddOff", reasonText), text);
            // Vuelve solo únicamente si lo que faltaba eran varias sesiones; lo de las ventanas
            // elevadas vale siempre.
            var auto = BackendText.GetForCulture(lang, "rdpwrap.remoteIddAuto");
            if (reason == "rdpTcpNotListening") Assert.DoesNotContain(auto, text); else Assert.Contains(auto, text);
            Assert.EndsWith(BackendText.GetForCulture(lang, "rdpwrap.remoteIddElevated"), text);
        }
    }

    private const string Setup = "thirdParty|TermWrap.dll|10.0.26100.1";

    [Theory]
    [InlineData("singleSession", true, "thirdParty", true)]
    [InlineData("notLoaded", true, "thirdParty", true)]
    [InlineData("singleSession", true, "server", true)]
    [InlineData("singleSession", true, "multiSessionEdition", true)]
    [InlineData("singleSession", false, "thirdParty", false)]        // configurado pero sin cargar
    [InlineData("singleSession", false, null, false)]
    [InlineData("singleSession", true, "observed", false)]           // termsrv.dll de serie
    [InlineData("rdpTcpNotListening", true, "thirdParty", false)]    // ya se probó y falló
    [InlineData("deviceFailed", true, "thirdParty", false)]
    public void ComesBackOnlyWhenSeveralSessionsWereMissing(string reason, bool allowed, string? source, bool expected) =>
        Assert.Equal(expected, RdpWrapperManager.ShouldRetryRemoteIdd(reason, allowed, source, Setup, retriedWith: null));

    [Fact]
    public void TriesOncePerComponentAndTermsrvVersion()
    {
        RdpWrapperManager.WriteRemoteIddOff(Off, "singleSession", Setup);
        var retried = RdpWrapperManager.ReadRemoteIddRetry(Off);
        Assert.Equal(Setup, retried);
        Assert.False(RdpWrapperManager.ShouldRetryRemoteIdd("singleSession", true, "thirdParty", Setup, retried));
        var afterUpdate = RdpWrapperManager.MultiRdpSetup("thirdParty", "TermWrap.dll", "10.0.26100.2");
        Assert.True(RdpWrapperManager.ShouldRetryRemoteIdd("singleSession", true, "thirdParty", afterUpdate, retried));
    }

    [Fact]
    public void OffFileFromEarlierVersionsHasNoRetry()
    {
        File.WriteAllText(Off, """{"reason":"singleSession","when":"2026-12-01T10:00:00+01:00"}""");
        Assert.Null(RdpWrapperManager.ReadRemoteIddRetry(Off));
        Assert.Equal("singleSession", RdpWrapperManager.ReadRemoteIddOff(Off, Install, remoteIddActive: false));
    }
}
