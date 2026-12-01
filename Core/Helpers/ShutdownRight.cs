using OpenStreamMS.Services;
using System.Security.Principal;

namespace OpenStreamMS.Core.Helpers;

/// <summary>
/// Un puesto exclusivo no puede apagar ni reiniciar el equipo (solo la consola); una sesión
/// remota o un puesto no exclusivo sí. Windows da "Apagar el sistema" (SeShutdownPrivilege) al
/// grupo Usuarios, y los usuarios aislados (osms-*) son usuarios estándar: aunque NoClose les
/// quite los botones, podrían apagar con <c>shutdown /s</c>. El derecho es por cuenta, no por
/// sesión, así que mientras haya un puesto exclusivo se le quita al grupo Usuarios y se da
/// explícitamente a cada usuario aislado que sí puede (<see cref="SetForUser"/>).
/// <para>
/// Administradores no basta para la consola: un administrador usa el token filtrado del UAC
/// (Explorer, el menú Inicio), y ese token no recibe los derechos del grupo Administradores.
/// Sin el grupo Usuarios, Inicio → Suspender/Apagar no hacía nada (issue #105). Por eso las
/// cuentas locales que no son osms-* y quien tenga sesión en la consola lo reciben en su propia
/// cuenta (<see cref="KeepForConsoleUsers"/>).
/// </para>
/// Vale desde el siguiente inicio de sesión de cada usuario (los privilegios van en el token).
/// Se anota en disco si se quitó al grupo y a qué cuentas se dio, para deshacerlo al desinstalar.
/// </summary>
internal static class ShutdownRight
{
    private const string Privilege = "SeShutdownPrivilege";
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenStreamMS");
    private static readonly string JournalPath = Path.Combine(DataDir, "shutdown-right-removed");
    /// <summary>SIDs (uno por línea) a los que OpenStreamMS dio el derecho y que no lo tenían.</summary>
    private static readonly string GrantedPath = Path.Combine(DataDir, "shutdown-right-granted");
    private static readonly object Gate = new();
    private static string? _lastConsoleUser;

    /// <summary>
    /// Antes de que el usuario aislado inicie sesión: si puede apagar, se le da el derecho a él
    /// (no depende del grupo Usuarios); si no, se le quita y se retira también al grupo.
    /// </summary>
    public static void SetForUser(string username, bool allow)
    {
        try
        {
            var sid = (SecurityIdentifier)new NTAccount(username).Translate(typeof(SecurityIdentifier));
            lock (Gate)
            {
                using (var policy = LsaPolicy.Open())
                {
                    if (allow) policy.Add(sid, Privilege);
                    else if (policy.Has(sid, Privilege)) policy.Remove(sid, Privilege);
                }
                if (!allow) RestrictToAdministrators();
            }
            Logger.Log($"[Seguridad] '{username}' {(allow ? "puede" : "no puede")} apagar ni reiniciar el equipo.");
        }
        catch (Exception ex)
        {
            Logger.Warning($"[Seguridad] No se pudo ajustar 'Apagar el sistema' para '{username}': {ex.Message}");
        }
    }

    /// <summary>Quita "Apagar el sistema" al grupo Usuarios (idempotente).</summary>
    private static void RestrictToAdministrators()
    {
        try
        {
            using var policy = LsaPolicy.Open();
            policy.Add(Admins, Privilege);              // los administradores elevados
            // Siempre, aunque el grupo ya no lo tenga: repara los equipos donde se quitó sin esto.
            KeepForConsoleUsers(policy);
            if (!policy.Has(Users, Privilege)) return;
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(JournalPath, DateTime.Now.ToString("O"));
            policy.Remove(Users, Privilege);
            Logger.Log("[Seguridad] 'Apagar el sistema' retirado del grupo Usuarios (hay puestos exclusivos): lo conservan los administradores, las cuentas locales y los usuarios aislados que pueden.");
        }
        catch (Exception ex)
        {
            Logger.Warning($"[Seguridad] No se pudo retirar 'Apagar el sistema' del grupo Usuarios: {ex.Message}");
        }
    }

    /// <summary>
    /// Da el derecho en su propia cuenta a las cuentas locales que no son osms-* y a quien tenga
    /// sesión en la consola (puede ser de dominio o de Microsoft), para que su token filtrado lo
    /// tenga. Las que ya lo tenían no se apuntan: al desinstalar solo se quita lo que dio OpenStreamMS.
    /// </summary>
    private static void KeepForConsoleUsers(LsaPolicy policy)
    {
        string? consoleUser = ConsoleSession.TryGetUser(out _, out var domain, out var user) ? $"{domain}\\{user}" : null;
        var names = AccountsToKeep(IsolatedUserManager.ListLocalAccounts().Select(a => a.Name), consoleUser, Environment.MachineName);
        var granted = ReadGranted();
        int added = 0;
        foreach (var name in names)
        {
            try
            {
                var sid = (SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier));
                if (policy.Has(sid, Privilege)) continue;
                policy.Add(sid, Privilege);
                granted.Add(sid.Value);
                added++;
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Seguridad] No se pudo dar 'Apagar el sistema' a '{name}': {ex.Message}");
            }
        }
        if (added == 0) return;
        Directory.CreateDirectory(DataDir);
        File.WriteAllLines(GrantedPath, granted);
        Logger.Log($"[Seguridad] 'Apagar el sistema' dado en su propia cuenta a {added} cuenta(s) para la consola (sin el grupo Usuarios, el menú Inicio no podía apagar ni suspender).");
    }

    /// <summary>
    /// Cuentas que conservan el derecho por su cuenta: las locales que no gestiona OpenStreamMS
    /// y el usuario de la consola (<c>DOMINIO\usuario</c>) si tampoco es osms-*. Sin repetidos:
    /// una cuenta local en la consola ya está en la lista por su nombre.
    /// </summary>
    internal static List<string> AccountsToKeep(IEnumerable<string> localAccounts, string? consoleUser, string machineName)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in localAccounts)
        {
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith("osms-", StringComparison.OrdinalIgnoreCase)) continue;
            if (seen.Add(name)) result.Add(name);
        }
        if (!string.IsNullOrWhiteSpace(consoleUser))
        {
            int slash = consoleUser.IndexOf('\\');
            string domain = slash > 0 ? consoleUser[..slash] : "";
            string user = consoleUser[(slash + 1)..];
            bool local = domain.Length == 0 || domain.Equals(machineName, StringComparison.OrdinalIgnoreCase);
            string name = local ? user : consoleUser;
            if (user.Length > 0 && !user.StartsWith("osms-", StringComparison.OrdinalIgnoreCase) && seen.Add(name))
                result.Add(name);
        }
        return result;
    }

    /// <summary>
    /// Llamado cada pocos segundos por el servicio: mientras el grupo Usuarios no tenga el
    /// derecho, el usuario que entre en la consola lo recibe en su cuenta (una cuenta creada
    /// después de quitarlo, o de dominio). Vale desde su siguiente inicio de sesión.
    /// </summary>
    public static void EnsureConsoleUser()
    {
        if (!File.Exists(JournalPath)) return;
        string current = ConsoleSession.TryGetUser(out _, out var domain, out var user) ? $"{domain}\\{user}" : "";
        if (current == _lastConsoleUser) return;
        _lastConsoleUser = current;
        try
        {
            lock (Gate)
            {
                using var policy = LsaPolicy.Open();
                KeepForConsoleUsers(policy);
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"[Seguridad] No se pudo comprobar 'Apagar el sistema' de la consola: {ex.Message}");
        }
    }

    private static HashSet<string> ReadGranted()
    {
        try
        {
            return File.Exists(GrantedPath)
                ? new HashSet<string>(File.ReadAllLines(GrantedPath).Select(l => l.Trim()).Where(l => l.StartsWith("S-1-")), StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (IOException) { return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
    }

    /// <summary>
    /// Devuelve el derecho al grupo Usuarios si OpenStreamMS se lo quitó y lo retira de las
    /// cuentas a las que se lo dio (al desinstalar).
    /// </summary>
    public static void Restore()
    {
        try
        {
            using var policy = LsaPolicy.Open();
            if (File.Exists(JournalPath))
            {
                policy.Add(Users, Privilege);
                File.Delete(JournalPath);
                Logger.Log("[Seguridad] 'Apagar el sistema' devuelto al grupo Usuarios.");
            }
            foreach (var value in ReadGranted())
            {
                try { policy.Remove(new SecurityIdentifier(value), Privilege); }
                catch (Exception ex) { Logger.Warning($"[Seguridad] No se pudo quitar 'Apagar el sistema' a {value}: {ex.Message}"); }
            }
            if (File.Exists(GrantedPath)) File.Delete(GrantedPath);
        }
        catch (Exception ex)
        {
            Logger.Warning($"[Seguridad] No se pudo devolver 'Apagar el sistema' al grupo Usuarios: {ex.Message}");
        }
    }
}
