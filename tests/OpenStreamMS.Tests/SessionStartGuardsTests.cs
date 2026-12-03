using OpenStreamMS.Core.Api;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

/// <summary>
/// Issue #80: tras reiniciar, la sesión RDP de auto-arranque tardaba más de 30 s en iniciar
/// sesión y se daba por fallida; y dos sesiones con el mismo usuario de Windows acababan en la
/// misma sesión de Windows, así que parar una cerraba las dos.
/// </summary>
public sealed class SessionStartGuardsTests
{
    [Fact]
    public void WaitsLongerRightAfterBoot()
    {
        Assert.Equal(TimeSpan.FromMinutes(2), RdpSessionCreator.SessionWaitLimit(TimeSpan.FromSeconds(40)));
        Assert.Equal(TimeSpan.FromMinutes(2), RdpSessionCreator.SessionWaitLimit(TimeSpan.FromMinutes(4.9)));
        Assert.Equal(TimeSpan.FromSeconds(30), RdpSessionCreator.SessionWaitLimit(TimeSpan.FromMinutes(5)));
        Assert.Equal(TimeSpan.FromSeconds(30), RdpSessionCreator.SessionWaitLimit(TimeSpan.FromHours(3)));
    }

    private static StreamSession Rdp(string name, string user, string domain = ".") =>
        new() { Id = Guid.NewGuid(), Name = name, Username = user, Domain = domain };

    [Fact]
    public void SameLocalUserIsFoundWhateverTheCaseOrDomainSpelling()
    {
        var a = Rdp("Salón", "Ti");
        var b = Rdp("Dormitorio", "ti", "PC");
        Assert.Same(a, StreamSessionService.FindSameWindowsUser(b, [a], "PC"));
    }

    [Fact]
    public void DifferentUsersAndDomainsDoNotClash()
    {
        var a = Rdp("Salón", "Ti");
        Assert.Null(StreamSessionService.FindSameWindowsUser(Rdp("Otro", "Startic"), [a], "PC"));
        Assert.Null(StreamSessionService.FindSameWindowsUser(Rdp("Dominio", "Ti", "EMPRESA"), [a], "PC"));
    }

    [Fact]
    public void ASessionDoesNotClashWithItself()
    {
        var a = Rdp("Salón", "Ti");
        Assert.Null(StreamSessionService.FindSameWindowsUser(a, [a], "PC"));
    }

    [Fact]
    public void LocalAndIsolatedSessionsUseTheirOwnUser()
    {
        var local = new StreamSession { Id = Guid.NewGuid(), Name = "Local", Local = true };
        var isolatedA = new StreamSession { Id = Guid.NewGuid(), Name = "A", Isolated = true };
        var isolatedB = new StreamSession { Id = Guid.NewGuid(), Name = "B", Isolated = true };
        Assert.Null(StreamSessionService.FindSameWindowsUser(local, [isolatedA, isolatedB], "PC"));
        Assert.Null(StreamSessionService.FindSameWindowsUser(isolatedA, [local, isolatedB], "PC"));
        // Una aislada que reutiliza el usuario conservado de otra sí choca con ella.
        var reused = new StreamSession { Id = Guid.NewGuid(), Name = "C", Isolated = true, IsolatedUsername = isolatedA.GetIsolatedUser() };
        Assert.Same(isolatedA, StreamSessionService.FindSameWindowsUser(reused, [isolatedA], "PC"));
    }
}
