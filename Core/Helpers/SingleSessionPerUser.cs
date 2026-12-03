using Microsoft.Win32;
using OpenStreamMS.Services;

namespace OpenStreamMS.Core.Helpers;

/// <summary>
/// La opción de Windows "una sesión por usuario" (<c>fSingleSessionPerUser</c>, la casilla
/// "Single session per user" de RDPConf y la directiva "Restringir a los usuarios de Servicios
/// de Escritorio remoto a una única sesión"). Windows la trae a 1: al iniciar sesión, un usuario
/// que ya tiene sesión vuelve a la suya en vez de abrir otra.
/// <para>
/// Un puesto o un stream con el mismo usuario que la consola necesita una segunda sesión para
/// ese usuario, y con 1 termsrv le devolvería la de consola. Para ese caso se pone a 0 solo
/// mientras se conecta (<see cref="Suspend"/>) y se deja como estaba en cuanto la sesión existe:
/// el valor solo cuenta al iniciar o reconectar una sesión. Dejarlo a 0 de forma permanente,
/// como hacían las versiones anteriores, rompe el cambio rápido de usuario en la consola
/// (A → B → A abre otra sesión de A y deja la anterior colgada).
/// </para>
/// <para>
/// El valor original se anota en el registro antes de cambiarlo, así que una caída en medio
/// se repara al arrancar el servicio o al desinstalarlo (<see cref="RestoreSaved"/>).
/// </para>
/// </summary>
internal static class SingleSessionPerUser
{
    private const string TsKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
    private const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
    private const string Name = "fSingleSessionPerUser";
    private const string SavedKey = @"SOFTWARE\OpenStreamMS\SingleSessionPerUser";
    /// <summary>Valor que había antes de ponerlo a 0 (-1 = no existía).</summary>
    private const string SavedOriginal = "Original";
    /// <summary>Ya se deshizo el 0 permanente que dejaban las versiones anteriores.</summary>
    private const string SavedMigrated = "LegacyZeroUndone";
    private const int Missing = -1;

    private static readonly object _lock = new();
    private static int _holders;
    /// <summary>Valor puesto mientras hay <see cref="_holders"/>: 0 (<see cref="Suspend"/>) o 1 (<see cref="ReturnToOwnSession"/>).</summary>
    private static int _heldValue;

    /// <summary>
    /// Al volver a conectar una sesión desconectada: con el valor a 0, Windows no la devuelve y
    /// abre otra sesión vacía para el mismo usuario (la buena se queda desconectada, con sus
    /// programas). Se pone a 1 solo mientras se conecta y vuelve al valor que había al liberar el
    /// resultado. No hace nada si ya está a 1 (o sin valor, que Windows trata como 1).
    /// </summary>
    public static IDisposable ReturnToOwnSession()
    {
        lock (_lock)
        {
            if (ForcedByPolicy() is 0)
            {
                Logger.Warning($"[RDP] Una directiva fuerza {Name}=0 (HKLM\\{PolicyKey}): al reconectar, Windows " +
                               "puede abrir otra sesión para el usuario en vez de devolverle la suya.");
                return Released.Instance;
            }
            return Hold(1, "mientras se reconecta la sesión del usuario");
        }
    }

    /// <summary>
    /// Permite una segunda sesión del mismo usuario hasta que se libere el resultado. No hace
    /// nada si ya está a 0 (lo eligió el usuario) o si una directiva la fuerza (la directiva
    /// gana al valor normal; solo se avisa).
    /// </summary>
    public static IDisposable Suspend()
    {
        lock (_lock)
        {
            if (ForcedByPolicy() is int forced && forced != 0)
            {
                Logger.Warning($"[RDP] Una directiva fuerza {Name}={forced} (HKLM\\{PolicyKey}): Windows " +
                               "devolverá al puesto la sesión que el usuario ya tiene abierta. Desactiva " +
                               "\"Restringir a los usuarios de Servicios de Escritorio remoto a una única " +
                               "sesión\" o usa para el puesto un usuario distinto.");
                return Released.Instance;
            }

            return Hold(0, "mientras se conecta la segunda sesión del usuario");
        }
    }

    /// <summary>Pone <paramref name="value"/> hasta que se libere el resultado (con <see cref="_lock"/> tomado).</summary>
    private static IDisposable Hold(int value, string why)
    {
        if (_holders > 0)
        {
            if (_heldValue == value) { _holders++; return new Holder(); }
            // Las conexiones van de una en una (RdpSessionCreator.ConnectLock): no debería pasar.
            Logger.Warning($"[RDP] {Name} ya está a {_heldValue} para otra conexión; no se cambia a {value}.");
            return Released.Instance;
        }
        int current = ReadCurrent();
        if (current == value || (value == 1 && current == Missing)) return Released.Instance;
        if (!Save(current)) return Released.Instance;   // sin anotarlo no se toca
        if (!Write(value)) { DeleteSaved(); return Released.Instance; }
        Logger.Log($"[RDP] {Name}: {Describe(current)} → {value} {why}.");
        _heldValue = value;
        _holders = 1;
        return new Holder();
    }

    /// <summary>
    /// Al arrancar el servicio o al desinstalarlo: deja el valor como estaba si una caída lo
    /// dejó a 0. La primera vez, además, deshace el 0 que dejaban las versiones anteriores.
    /// </summary>
    public static void RestoreSaved()
    {
        lock (_lock)
        {
            if (_holders > 0) return;
            try
            {
                using var saved = Registry.LocalMachine.CreateSubKey(SavedKey, writable: true);
                if (saved.GetValue(SavedOriginal) is int original)
                {
                    Restore(original);
                }
                else if (saved.GetValue(SavedMigrated) is null && ReadCurrent() == 0)
                {
                    // Hasta esta versión se ponía a 0 en cada conexión y no se devolvía nunca.
                    // No se sabe qué había antes: se vuelve al valor de Windows. Quien lo quiera
                    // a 0 puede volver a ponerlo; desde ahora se respeta.
                    if (Write(1))
                        Logger.Log($"[RDP] {Name} estaba a 0 por versiones anteriores de OpenStreamMS: vuelve a 1 (el valor de Windows).");
                }
                saved.SetValue(SavedMigrated, 1, RegistryValueKind.DWord);
            }
            catch (Exception ex)
            {
                Logger.Warning($"[RDP] No se pudo restaurar {Name}: {ex.Message}");
            }
        }
    }

    private static void Release()
    {
        lock (_lock)
        {
            if (_holders == 0 || --_holders > 0) return;
            try
            {
                using var saved = Registry.LocalMachine.OpenSubKey(SavedKey);
                if (saved?.GetValue(SavedOriginal) is int original) Restore(original);
            }
            catch (Exception ex)
            {
                Logger.Warning($"[RDP] No se pudo restaurar {Name}: {ex.Message}");
            }
        }
    }

    private static void Restore(int original)
    {
        bool ok = original == Missing ? DeleteValue() : Write(original);
        if (!ok) return;   // se reintenta en el siguiente arranque
        DeleteSaved();
        Logger.Log($"[RDP] {Name} restaurado: {Describe(original)}.");
    }

    private static int ReadCurrent()
    {
        using var key = Registry.LocalMachine.OpenSubKey(TsKey);
        return key?.GetValue(Name) is int value ? value : Missing;
    }

    private static int? ForcedByPolicy()
    {
        try
        {
            using var policy = Registry.LocalMachine.OpenSubKey(PolicyKey);
            return policy?.GetValue(Name) as int?;
        }
        catch { return null; }
    }

    private static bool Save(int original)
    {
        try
        {
            using var saved = Registry.LocalMachine.CreateSubKey(SavedKey, writable: true);
            saved.SetValue(SavedOriginal, original, RegistryValueKind.DWord);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warning($"[RDP] No se pudo anotar {Name} antes de cambiarlo; no se toca: {ex.Message}");
            return false;
        }
    }

    private static void DeleteSaved()
    {
        try
        {
            using var saved = Registry.LocalMachine.OpenSubKey(SavedKey, writable: true);
            saved?.DeleteValue(SavedOriginal, throwOnMissingValue: false);
        }
        catch (Exception ex) { Logger.Warning($"[RDP] No se pudo borrar la nota de {Name}: {ex.Message}"); }
    }

    private static bool Write(int value)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(TsKey, writable: true);
            key.SetValue(Name, value, RegistryValueKind.DWord);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warning($"[RDP] No se pudo escribir {Name}={value}: {ex.Message}");
            return false;
        }
    }

    private static bool DeleteValue()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(TsKey, writable: true);
            key?.DeleteValue(Name, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warning($"[RDP] No se pudo borrar {Name}: {ex.Message}");
            return false;
        }
    }

    private static string Describe(int value) => value == Missing ? "sin valor" : value.ToString();

    private sealed class Holder : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Release();
        }
    }

    private sealed class Released : IDisposable
    {
        public static readonly Released Instance = new();
        public void Dispose() { }
    }
}
