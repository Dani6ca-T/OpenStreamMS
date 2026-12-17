namespace OpenStreamMS.Services.Hud;

/// <summary>
/// Qué puertos XInput lee el HUD en cada vuelta. Un puerto con mando se lee siempre (Guía + Back
/// tiene que responder al momento); uno vacío solo cada <see cref="EmptyProbeMs"/>. Leer un puerto
/// vacío cuesta unos 0,13-0,2 ms de CPU, frente a 0,002 ms si hay mando, y el HUD lee cada 40 ms
/// en cada sesión: con los cuatro vacíos era un 1,5 % de un núcleo por sesión, siempre. Microsoft
/// recomienda mirar los puertos vacíos solo cada pocos segundos.
/// <para>
/// Un mando que se conecta tarda como mucho <see cref="EmptyProbeMs"/> en verse, o nada si llega
/// un aviso de cambio de dispositivos (<see cref="ProbeAllNow"/>). No es seguro entre hilos: lo usa
/// solo el hilo que lee los mandos.
/// </para>
/// </summary>
internal sealed class XInputSlotSchedule
{
    public const int Slots = 4;
    public const long EmptyProbeMs = 2000;

    private readonly bool[] _connected = new bool[Slots];
    private readonly long[] _nextProbe = new long[Slots];   // 0: leer en la próxima vuelta

    /// <summary>true si hay que leer el puerto <paramref name="slot"/> en esta vuelta.</summary>
    public bool ShouldRead(int slot, long now) => _connected[slot] || now >= _nextProbe[slot];

    /// <summary>Resultado de leer el puerto: si está vacío, no se vuelve a mirar hasta dentro de <see cref="EmptyProbeMs"/>.</summary>
    public void Report(int slot, bool connected, long now)
    {
        _connected[slot] = connected;
        if (!connected) _nextProbe[slot] = now + EmptyProbeMs;
    }

    /// <summary>Los dispositivos cambiaron: los puertos vacíos se miran en la próxima vuelta.</summary>
    public void ProbeAllNow() => Array.Clear(_nextProbe);
}
