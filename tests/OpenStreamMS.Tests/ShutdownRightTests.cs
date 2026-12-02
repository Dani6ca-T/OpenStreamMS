using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

/// <summary>
/// Al quitar "Apagar el sistema" al grupo Usuarios por un puesto exclusivo, la consola tiene que
/// conservarlo en su propia cuenta: el token filtrado del UAC de un administrador no recibe los
/// derechos del grupo Administradores, y el menú Inicio no podía suspender ni apagar (issue #105).
/// </summary>
public sealed class ShutdownRightTests
{
    [Fact]
    public void LocalAccountsKeepTheRightButIsolatedUsersDoNot()
    {
        var names = ShutdownRight.AccountsToKeep(["Mario", "osms-1a2b3c4d5e6f", "Invitado2", "OSMS-ABCDEF"], null, "PC");
        Assert.Equal(["Mario", "Invitado2"], names);
    }

    [Fact]
    public void LocalConsoleUserIsNotAddedTwice()
    {
        var names = ShutdownRight.AccountsToKeep(["Mario"], @"PC\mario", "pc");
        Assert.Equal(["Mario"], names);
    }

    [Fact]
    public void DomainConsoleUserIsAddedWithItsDomain()
    {
        // Mismo nombre corto que una cuenta local, pero es otra cuenta.
        var names = ShutdownRight.AccountsToKeep(["mario"], @"EMPRESA\mario", "PC");
        Assert.Equal(["mario", @"EMPRESA\mario"], names);
    }

    [Fact]
    public void IsolatedUserAtTheConsoleIsLeftOut()
    {
        var names = ShutdownRight.AccountsToKeep([], @"PC\osms-1a2b3c4d5e6f", "PC");
        Assert.Empty(names);
    }

    [Fact]
    public void NoConsoleUserKeepsOnlyLocalAccounts()
    {
        Assert.Equal(["Ana"], ShutdownRight.AccountsToKeep(["Ana", " ", ""], "", "PC"));
    }
}
