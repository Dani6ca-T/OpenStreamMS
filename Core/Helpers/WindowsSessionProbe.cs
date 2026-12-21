using System.Runtime.InteropServices;

namespace OpenStreamMS.Core.Helpers;

/// <summary>
/// Estado de una sesión de Windows según WTS. Que exista un id de sesión no prueba que haya un
/// usuario dentro: la pantalla de inicio de sesión, una sesión en cierre o un listener también
/// tienen id. Según lo reportado, Sunshine sale con 0 al recibir WM_ENDSESSION; el momento
/// exacto en que WTS deja de ver al usuario durante el logoff es NOT VERIFIED.
/// </summary>
internal static class WindowsSessionProbe
{
    private const int WtsUserName = 5;
    private const int WtsConnectState = 8;

    // WTS_CONNECTSTATE_CLASS
    private const int WtsActive = 0;
    private const int WtsConnected = 1;
    private const int WtsConnectQuery = 2;
    private const int WtsShadow = 3;
    private const int WtsDisconnected = 4;

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "WTSQuerySessionInformationW")]
    private static extern bool WTSQuerySessionInformation(
        IntPtr hServer, uint sessionId, int wtsInfoClass,
        out IntPtr ppBuffer, out int pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    /// <summary>
    /// true si WTS informa de un usuario iniciado en una sesión viva. Una sesión desconectada
    /// sigue teniendo usuario iniciado. Durante un cierre de sesión el instante en que WTS deja
    /// de ver al usuario es NO VERIFICADO. Solo se consulta una vez, sin esperas.
    /// </summary>
    public static bool IsUserSignedIn(uint sessionId)
    {
        if (sessionId == 0) return false;
        try
        {
            if (!TryQueryConnectState(sessionId, out int state)) return false;
            return IsUserSignedInState(state, QueryString(sessionId, WtsUserName));
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsUserSignedInState(int connectState, string? userName) =>
        !string.IsNullOrWhiteSpace(userName) &&
        connectState is WtsActive or WtsConnected or WtsConnectQuery or WtsShadow or WtsDisconnected;

    /// <summary>
    /// Un puesto RDP solo exige usuario iniciado en su sesión; uno local exige además que su
    /// sesión de arranque siga siendo la consola activa, porque tras un cambio de usuario en la
    /// consola el puesto ya no está en esa sesión. Cualquier sonda que lance cuenta como que no.
    /// </summary>
    internal static bool IsSeatSessionSignedIn(
        uint startSessionId,
        bool localSeat,
        Func<uint, bool> userSignedIn,
        Func<uint> activeConsole)
    {
        try
        {
            if (!userSignedIn(startSessionId)) return false;
            return !localSeat || activeConsole() == startSessionId;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryQueryConnectState(uint sessionId, out int state)
    {
        state = -1;
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WtsConnectState,
                out IntPtr buffer, out int bytes) || bytes < sizeof(int))
            return false;

        try { state = Marshal.ReadInt32(buffer); return true; }
        finally { WTSFreeMemory(buffer); }
    }

    private static string QueryString(uint sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass,
                out IntPtr buffer, out _))
            return "";
        try { return Marshal.PtrToStringUni(buffer) ?? ""; }
        finally { WTSFreeMemory(buffer); }
    }
}
