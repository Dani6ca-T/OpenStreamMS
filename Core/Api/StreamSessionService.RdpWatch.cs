using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services;

namespace OpenStreamMS.Core.Api;

/// <summary>Parámetros de una conexión RDP: tamaño, fps y micrófono redirigido (null, ninguno).</summary>
internal sealed record RdpLink(int Width, int Height, int FrameRate, string? Microphone);

/// <summary>
/// Vigilancia de la conexión RDP de las sesiones en marcha (issue #80). Windows puede cortar la
/// conexión RDP de una sesión sin cerrarla: en Windows 10, al cerrar otra sesión, el servicio de
/// Escritorio remoto también desconectaba la de al lado. La sesión de Windows y Sunshine siguen
/// vivos, pero sin pantalla: el panel la daba por en marcha y Moonlight recibía 503. Ahora se
/// vuelve a conectar con los mismos parámetros, sin cerrar la sesión.
/// </summary>
public partial class StreamSessionService
{
    private readonly RdpDropTracker _rdpDrops = new();

    /// <summary>
    /// Sesiones con una reconexión RDP en curso (de un puesto, de una compuesta o de esta
    /// vigilancia), con cuántas a la vez: mientras dura, la sesión está desconectada a propósito.
    /// </summary>
    private readonly Dictionary<Guid, int> _rdpReconnecting = [];

    private void BeginRdpReconnect(Guid id)
    {
        lock (_rdpReconnecting) _rdpReconnecting[id] = _rdpReconnecting.GetValueOrDefault(id) + 1;
    }

    private void EndRdpReconnect(Guid id)
    {
        lock (_rdpReconnecting)
        {
            if (_rdpReconnecting.GetValueOrDefault(id) <= 1) _rdpReconnecting.Remove(id);
            else _rdpReconnecting[id]--;
        }
    }

    private bool IsRdpReconnecting(Guid id)
    {
        lock (_rdpReconnecting) return _rdpReconnecting.ContainsKey(id);
    }

    /// <summary>Desde <see cref="MonitorAll"/>, cada 5 s.</summary>
    private void WatchDroppedRdp()
    {
        var watched = _sessions.Values
            .Where(s => s.State == SessionState.Running && !s.Local && !s.IsComposite && s.RdpSessionId > 0)
            .ToList();
        if (watched.Count == 0)
        {
            _rdpDrops.Retain([]);
            return;
        }

        HashSet<uint> disconnected;
        try { disconnected = RdpSessionCreator.DisconnectedSessions(); }
        catch (Exception ex)
        {
            Logger.Warning($"[RDP] No se pudo consultar el estado de las sesiones de Windows: {ex.Message}");
            return;
        }

        _rdpDrops.Retain(watched.Select(s => s.Id));
        var now = DateTime.UtcNow;
        foreach (var session in watched)
        {
            if (IsRdpReconnecting(session.Id)) continue;
            var decision = _rdpDrops.Observe(session.Id, disconnected.Contains(session.RdpSessionId), now);
            if (decision.Reconnect)
                _ = Task.Run(() => ReconnectDroppedRdp(session, decision.Attempt));
        }
    }

    private void ReconnectDroppedRdp(StreamSession session, int attempt)
    {
        Logger.SetSessionContext(session.Id);
        try
        {
            uint windowsSession = session.RdpSessionId;
            var link = session.CurrentRdpLink ?? new RdpLink(session.RdpWidth, session.RdpHeight, session.RdpFrameRate, null);
            Logger.Warning($"[{session.Name}] La sesión de Windows {windowsSession} se quedó sin conexión RDP; " +
                           $"reconectando ({link.Width}x{link.Height} @ {link.FrameRate} fps, intento {attempt})...", session.Id);
            ReconnectRdp(session.Id, link.Width, link.Height, link.FrameRate, link.Microphone);

            if (session.State != SessionState.Running) return;
            // Sunshine siguió vivo en la sesión desconectada, pero su captura se quedó sin pantalla
            // (o la reconexión cayó en otra sesión de Windows): se relanza en la sesión conectada.
            RelaunchSunshine(session, "reconexión RDP");
            Logger.Log($"[{session.Name}] Conexión RDP recuperada (sesión de Windows {session.RdpSessionId}).", session.Id);
        }
        catch (Exception ex)
        {
            Logger.Error($"[{session.Name}] No se pudo reconectar la sesión RDP (intento {attempt}): {ex.Message}. " +
                         $"Se reintentará en {RdpDropTracker.Backoff(attempt).TotalSeconds:0} s.", session.Id);
        }
        finally
        {
            Logger.SetSessionContext(null);
        }
    }
}

/// <summary>
/// Decide cuándo reconectar una sesión cuya conexión RDP se cayó: tras un margen (una reconexión
/// normal la deja desconectada ~1-2 s) y, si falla, con esperas crecientes.
/// </summary>
internal sealed class RdpDropTracker
{
    /// <summary>Tiempo desconectada antes de actuar: con la vigilancia cada 5 s, la segunda vez que se ve.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(4);

    /// <summary>Espera tras el intento <paramref name="attempt"/> antes del siguiente: 15, 30, 45 y luego 60 s.</summary>
    public static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Clamp(15 * attempt, 15, 60));

    public readonly record struct Decision(bool Reconnect, int Attempt);

    private sealed class Entry
    {
        public DateTime NextTry;
        public int Attempts;
    }

    private readonly Dictionary<Guid, Entry> _entries = [];

    /// <summary>Anota el estado de una sesión y dice si toca reconectarla ahora.</summary>
    public Decision Observe(Guid id, bool disconnected, DateTime now)
    {
        lock (_entries)
        {
            if (!disconnected)
            {
                _entries.Remove(id);
                return default;
            }
            if (!_entries.TryGetValue(id, out var e))
            {
                _entries[id] = new Entry { NextTry = now + Grace };
                return default;
            }
            if (now < e.NextTry) return default;
            e.Attempts++;
            e.NextTry = now + Backoff(e.Attempts);
            return new Decision(true, e.Attempts);
        }
    }

    /// <summary>Olvida las sesiones que ya no se vigilan (paradas, borradas).</summary>
    public void Retain(IEnumerable<Guid> ids)
    {
        var keep = ids.ToHashSet();
        lock (_entries)
            foreach (var id in _entries.Keys.Where(k => !keep.Contains(k)).ToList())
                _entries.Remove(id);
    }
}
