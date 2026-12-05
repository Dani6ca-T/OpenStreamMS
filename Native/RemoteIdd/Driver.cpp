// Driver.cpp — RemoteIdd, driver IddCx de sesión remota (spike).
//
// ⚠️ NO FUNCIONAL POR SÍ SOLO. IddCxAdapterInitAsync falla si el adaptador no lo creó
// la pila de escritorio remoto que atiende la sesión. Sin un proveedor de protocolo RDS
// propio (equivalente a DuoRds.dll) este driver no llega a inicializarse. Ver README.md.
//
// Estructura basada en el sample oficial Windows-driver-samples/video/IndirectDisplay,
// adaptada a sesión remota + entrega de frames por memoria compartida (SharedFrame.h).
//
// Mínima invasión: no escribe registro, no engancha nada de Windows. Todo lo que crea
// (objetos con nombre, textura compartida) muere con el WUDFHost del driver. El único fichero
// es el log de diagnóstico, y solo si install.ps1 lo ha creado.

#include "Driver.h"
#include <atomic>
#include <cstdio>
#include <new>
#include <utility>

using namespace Microsoft::WRL;
namespace osms::ridd {

// ------------------------------------------------------------------ util
// Además de OutputDebugString, se añade a %ProgramData%\OpenStreamMS\remoteidd-driver.log si
// existe: lo crea install.ps1 con escritura para LOCAL SERVICE (la cuenta del WUDFHost). Si no
// existe, no se crea.
static void Log(const wchar_t* fmt, ...)
{
    wchar_t buf[256];
    va_list args;
    va_start(args, fmt);
    _vsnwprintf_s(buf, _TRUNCATE, fmt, args);
    va_end(args);
    OutputDebugStringW(buf);

    wchar_t path[MAX_PATH];
    if (!ExpandEnvironmentStringsW(L"%ProgramData%\\OpenStreamMS\\remoteidd-driver.log", path, MAX_PATH))
        return;
    HANDLE f = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                           OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) return;
    SYSTEMTIME t;
    GetLocalTime(&t);
    wchar_t line[320];
    int n = swprintf_s(line, L"%02u:%02u:%02u.%03u [%lu] %ls", t.wHour, t.wMinute, t.wSecond,
                       t.wMilliseconds, GetCurrentProcessId(), buf);
    char utf8[960];
    int len = n > 0 ? WideCharToMultiByte(CP_UTF8, 0, line, n, utf8, sizeof(utf8), nullptr, nullptr) : 0;
    DWORD written = 0;
    if (len > 0) WriteFile(f, utf8, static_cast<DWORD>(len), &written, nullptr);
    CloseHandle(f);
}

// B2: sesión del puesto. El WUDFHost corre en la sesión 0, así que no sale del proceso. La
// envía el proveedor con IOCTL_REMOTEIDD_SET_SESSION desde OnDriverLoad, pero Terminal
// Services no siempre lo llama: por eso también se lee del id de instancia que pone
// RemoteDisplayEnum (...&SessionId_0008, en decimal; ver SessionFromInstance). El IOCTL manda.
// 0 = aún desconocida (la sesión 0 nunca es un puesto). Hay un WUDFHost por dispositivo
// (ProcessSharingDisabled) y un dispositivo por sesión, así que basta con un global.
static std::atomic<UINT32> g_seatSession{ 0 };

// Slot y eventos de la sesión, vivos mientras viva el driver. Los SwapChainProcessor los crean
// en el primer frame y los cierran al perder el swapchain; con el escritorio quieto puede no
// haber frame, y Sunshine (que solo abre, nunca crea) no arrancaba ("no frame slot"). Este
// publicador sin dispositivo D3D solo los mantiene abiertos con la versión puesta.
static SRWLOCK g_sharedLock = SRWLOCK_INIT;
static FramePublisher* g_sharedKeeper = nullptr;

static void KeepSharedObjects(UINT32 session)
{
    AcquireSRWLockExclusive(&g_sharedLock);
    if (!g_sharedKeeper)
        g_sharedKeeper = new (std::nothrow) FramePublisher(nullptr, nullptr, 0);
    if (g_sharedKeeper)
    {
        g_sharedKeeper->SetSession(session);
        if (g_sharedKeeper->Prepare())
            Log(L"RemoteIdd: objetos compartidos listos para la sesión %lu\n", session);
    }
    ReleaseSRWLockExclusive(&g_sharedLock);
}

// ------------------------------------------------------------------ modos (B3)
// Sin EDID: el monitor se crea con descripción vacía e IddCx pide los modos por
// EvtMonitorGetDefaultModes. Con USE_SMALLEST_MODE Windows arranca en el más pequeño y
// el modo real lo fija IddCxAdapterDisplayConfigUpdate (resolución del cliente).
//
// El monitor se anuncia con esta lista antes de que llegue el modo del cliente (IOCTL), y
// IddCxMonitorUpdateModes solo cambia los modos de destino: un modo que no esté aquí no
// llega a los modos del monitor y Windows retira la pantalla (OnDriverUnload, motivo 17).
// Por eso OpenStreamMS deja el modo de la conexión en el registro (OsmsSeatWidth/Height,
// OsmsRefreshHz) y SeatFromDevice lo lee antes de crear el monitor: BuildModes lo añade y
// cualquier resolución vale. La lista fija queda para cuando falta ese valor; cada modo base
// va también partido como los puestos en pantalla dividida: mitades (vertical: ancho/2;
// horizontal: alto/2) y cuartos (ancho/2 y alto/2). Ver AllModes.
struct ModeDef { DWORD Width, Height, VSync; };

// Hz que se aceptan del registro (OsmsRefreshHz) o del IOCTL. OpenStreamMS no pasa de 500 (en
// una sesión RDP Windows no compone más rápido), pero el driver admite hasta 1000 para probar
// un monitor a 1000 Hz que saque cada fotograma del juego en cuanto se presenta.
constexpr DWORD kMinHz = 24;
constexpr DWORD kMaxHz = 1000;
static const ModeDef kBaseModes[] = {
    { 3840, 2160,  60 }, { 3840, 2160, 120 },
    { 2560, 1440,  60 }, { 2560, 1440, 120 }, { 2560, 1440, 144 },
    { 1920, 1080,  60 }, { 1920, 1080, 120 }, { 1920, 1080, 144 }, { 1920, 1080, 240 },
    { 1600,  900,  60 },
    { 1280,  720,  60 }, { 1280,  720, 120 },
    { 1024,  768,  60 },
    {  800,  600,  60 },
    // Ultrapanorámicos, 16:10 y 5:4 (con mitades y cuartos de tamaño par).
    { 3440, 1440,  60 }, { 2560, 1080,  60 },
    { 2560, 1600,  60 }, { 1920, 1200,  60 }, { 1440,  900,  60 },
    { 1280, 1024,  60 },
    { 3840, 2160, 144 },
};
constexpr UINT kBaseCount = ARRAYSIZE(kBaseModes);
constexpr UINT kModeCount = kBaseCount * 4;     // entero, mitad vertical, mitad horizontal, cuarto

static bool SameMode(const ModeDef& a, const ModeDef& b)
{
    return a.Width == b.Width && a.Height == b.Height && a.VSync == b.VSync;
}

// Los modos base y sus partes, sin repetidos (p. ej. la mitad de 2560x1440 no se repite si ya
// es un modo base). Se calcula una vez.
static const ModeDef* AllModes(UINT* count)
{
    static ModeDef modes[kModeCount];
    static UINT n = [] {
        UINT k = 0;
        for (const auto& b : kBaseModes)
        {
            const ModeDef parts[] = {
                b,
                { b.Width / 2, b.Height,     b.VSync },
                { b.Width,     b.Height / 2, b.VSync },
                { b.Width / 2, b.Height / 2, b.VSync },
            };
            for (const auto& m : parts)
            {
                bool seen = false;
                for (UINT i = 0; i < k && !seen; ++i) seen = SameMode(modes[i], m);
                if (!seen) modes[k++] = m;
            }
        }
        return k;
    }();
    *count = n;
    return modes;
}
constexpr ModeDef kDefaultConfig = { 1920, 1080, 60 };

// Modo del puesto: el que pide el cliente RDP (IOCTL v2) o kDefaultConfig. Si no está en
// AllModes se añade al final de la lista. g_adapter/g_monitor permiten aplicarlo aunque el
// IOCTL llegue con el monitor ya creado. Todo bajo g_modeLock.
static SRWLOCK g_modeLock = SRWLOCK_INIT;
static ModeDef g_seatMode = kDefaultConfig;
// Escala de la pantalla en % (OsmsScalePercent): la que Windows aplica a la sesión.
static UINT g_seatScale = 100;
// HDR del puesto (OsmsHdr = 1 en RDP-Tcp; OpenStreamMS lo escribe por sesión, como los Hz).
// g_hdr = lo pide la sesión Y este Windows tiene IddCx 1.10. Se decide en EvtDeviceAdd, antes
// de registrar los callbacks, y no cambia mientras vive el dispositivo (uno por sesión).
static bool g_seatHdr = false;
static bool g_hdr = false;
static IDDCX_ADAPTER g_adapter = nullptr;
static IDDCX_MONITOR g_monitor = nullptr;
// Si el último IddCxAdapterDisplayConfigUpdate salió bien. En Windows 10 falla con 0xD0000001
// mientras la sesión no tiene lista su pantalla: lo reintentan ScheduleModeRetry y el IOCTL.
static std::atomic<bool> g_modeApplied{ false };
// Con HDR (IddCxAdapterDisplayConfigUpdate2): el tamaño físico solo se puede mandar en la primera
// llamada que sale bien para cada monitor, y luego ya no. g_hdrConfigured = monitor que ya la
// tuvo. g_hdrApplyLock ordena las llamadas (el IOCTL y AdapterInitFinished pueden coincidir).
static SRWLOCK g_hdrApplyLock = SRWLOCK_INIT;
static IDDCX_MONITOR g_hdrConfigured = nullptr;
// Blanco SDR en nits del puesto en HDR (IddCx acepta 80-480). Fijo de momento.
constexpr UINT kHdrSdrWhiteNits = 200;
// Protege g_monitor mientras se usa en IddCx: EvtMonitorCleanup espera a que acabe un
// ApplySeatMode en curso (lo puede estar haciendo el hilo de reintento).
static SRWLOCK g_monitorLock = SRWLOCK_INIT;
// Reintento del modo en segundo plano (ver ScheduleModeRetry).
static HANDLE g_retryStop = nullptr;
static std::atomic<bool> g_retryRunning{ false };

// Valor DWORD de RDP-Tcp que OpenStreamMS deja antes de cada conexión; 0 si no está.
static DWORD ReadSeatValue(LPCWSTR name)
{
    DWORD value = 0, size = sizeof(value);
    return RegGetValueW(HKEY_LOCAL_MACHINE,
                        L"SYSTEM\\CurrentControlSet\\Control\\Terminal Server\\WinStations\\RDP-Tcp",
                        name, RRF_RT_REG_DWORD, nullptr, &value, &size) == ERROR_SUCCESS ? value : 0;
}

// Lo de IddCx 1.10 que hace falta para HDR. En Windows 10 y en Windows 11 anteriores no está:
// el puesto sigue en SDR aunque la sesión lo pida.
static bool HdrApiAvailable()
{
    return IDD_IS_FIELD_AVAILABLE(IDD_CX_CLIENT_CONFIG, EvtIddCxAdapterQueryTargetInfo)
        && IDD_IS_FUNCTION_AVAILABLE(IddCxSwapChainReleaseAndAcquireBuffer2)
        && IDD_IS_FUNCTION_AVAILABLE(IddCxMonitorUpdateModes2)
        && IDD_IS_FUNCTION_AVAILABLE(IddCxAdapterDisplayConfigUpdate2);
}

// Sesión y modo sin depender de OnDriverLoad: sesión del id de instancia; Hz, resolución y
// escala de RDP-Tcp. OpenStreamMS los escribe antes de cada conexión (RdpSessionCreator.
// ApplyRemoteIddMode) e install.ps1 deja unos Hz por defecto (RDP no transmite los Hz del
// cliente). La resolución llega también por el IOCTL v2, pero tarde: ver kBaseModes.
static void SeatFromDevice(WDFDEVICE device)
{
    // DEVPKEY_Device_InstanceId, definido aquí para no depender de initguid/devpkey.h.
    static const DEVPROPKEY kInstanceId = {
        { 0x78c34fc8, 0x104a, 0x4aca, { 0x9e, 0xa4, 0x52, 0x4d, 0x52, 0x99, 0x6e, 0x57 } }, 256 };
    WDF_DEVICE_PROPERTY_DATA prop;
    WDF_DEVICE_PROPERTY_DATA_INIT(&prop, &kInstanceId);
    WDFMEMORY memory = nullptr;
    DEVPROPTYPE type = 0;
    if (NT_SUCCESS(WdfDeviceAllocAndQueryPropertyEx(device, &prop, NonPagedPoolNx, WDF_NO_OBJECT_ATTRIBUTES,
                                                    &memory, &type)) && type == DEVPROP_TYPE_STRING)
    {
        size_t size = 0;
        auto* id = static_cast<const wchar_t*>(WdfMemoryGetBuffer(memory, &size));
        const wchar_t* tag = wcsstr(id, L"&SessionId_");
        ULONG session = tag ? wcstoul(tag + 11, nullptr, 10) : 0;
        UINT32 expected = 0;
        if (session != 0 && g_seatSession.compare_exchange_strong(expected, session))
        {
            Log(L"RemoteIdd: sesión del puesto %lu (id de instancia)\n", session);
            KeepSharedObjects(session);
        }
    }
    if (memory) WdfObjectDelete(memory);

    DWORD hz = ReadSeatValue(L"OsmsRefreshHz");
    DWORD width = ReadSeatValue(L"OsmsSeatWidth"), height = ReadSeatValue(L"OsmsSeatHeight");
    DWORD scale = ReadSeatValue(L"OsmsScalePercent");

    AcquireSRWLockExclusive(&g_modeLock);
    if (hz >= kMinHz && hz <= kMaxHz)
        g_seatMode.VSync = hz;
    if (width >= 640 && width <= 7680 && height >= 360 && height <= 4320)
    {
        g_seatMode.Width = width;
        g_seatMode.Height = height;
    }
    if (scale >= 100 && scale <= 500)
        g_seatScale = scale;
    ModeDef seat = g_seatMode;
    UINT seatScale = g_seatScale;
    ReleaseSRWLockExclusive(&g_modeLock);
    Log(L"RemoteIdd: modo inicial %lux%lu@%lu, escala %u %%, %ls\n", seat.Width, seat.Height, seat.VSync,
        seatScale, g_hdr ? L"HDR" : g_seatHdr ? L"SDR (HDR pedido, pero este Windows no tiene IddCx 1.10)" : L"SDR");
}

// Lista de modos (AllModes + el del puesto si falta). Devuelve cuántos y cuál es el preferido.
static UINT BuildModes(ModeDef (&out)[kModeCount + 1], UINT* preferred)
{
    AcquireSRWLockShared(&g_modeLock);
    ModeDef seat = g_seatMode;
    ReleaseSRWLockShared(&g_modeLock);

    UINT count = 0;
    const ModeDef* all = AllModes(&count);
    UINT n = 0;
    *preferred = count;
    for (UINT i = 0; i < count; ++i)
    {
        if (SameMode(all[i], seat)) *preferred = n;
        out[n++] = all[i];
    }
    if (*preferred == count)
        out[n++] = seat;            // preferred ya apunta a esa última posición
    return n;
}

static void FillSignalInfo(DISPLAYCONFIG_VIDEO_SIGNAL_INFO& mode, const ModeDef& m, bool monitorMode)
{
    mode.totalSize.cx = mode.activeSize.cx = m.Width;
    mode.totalSize.cy = mode.activeSize.cy = m.Height;
    // Monitor: divisor 0; destino: 1 (igual que el sample de Microsoft).
    mode.AdditionalSignalInfo.vSyncFreqDivider = monitorMode ? 0 : 1;
    mode.AdditionalSignalInfo.videoStandard = 255;
    mode.vSyncFreq.Numerator = m.VSync;
    mode.vSyncFreq.Denominator = 1;
    mode.hSyncFreq.Numerator = m.VSync * m.Height;
    mode.hSyncFreq.Denominator = 1;
    mode.scanLineOrdering = DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE;
    mode.pixelRate = static_cast<UINT64>(m.VSync) * m.Width * m.Height;
}

static IDDCX_MONITOR_MODE MonitorMode(const ModeDef& m, IDDCX_MONITOR_MODE_ORIGIN origin)
{
    IDDCX_MONITOR_MODE mode = {};
    mode.Size = sizeof(mode);
    mode.Origin = origin;
    FillSignalInfo(mode.MonitorVideoSignalInfo, m, true);
    return mode;
}

static IDDCX_TARGET_MODE TargetMode(const ModeDef& m)
{
    IDDCX_TARGET_MODE mode = {};
    mode.Size = sizeof(mode);
    FillSignalInfo(mode.TargetVideoSignalInfo.targetVideoSignalInfo, m, false);
    return mode;
}

// HDR: Windows solo deja activarlo con 10 bits por componente (o tramado); 8 queda para SDR.
static IDDCX_WIRE_BITS_PER_COMPONENT HdrBits()
{
    IDDCX_WIRE_BITS_PER_COMPONENT bits = {};
    bits.Rgb = IDDCX_BITS_PER_COMPONENT_8 | IDDCX_BITS_PER_COMPONENT_10;
    return bits;
}

static IDDCX_MONITOR_MODE2 MonitorMode2(const ModeDef& m, IDDCX_MONITOR_MODE_ORIGIN origin)
{
    IDDCX_MONITOR_MODE2 mode = {};
    mode.Size = sizeof(mode);
    mode.Origin = origin;
    FillSignalInfo(mode.MonitorVideoSignalInfo, m, true);
    mode.BitsPerComponent = HdrBits();
    return mode;
}

static IDDCX_TARGET_MODE2 TargetMode2(const ModeDef& m)
{
    IDDCX_TARGET_MODE2 mode = {};
    mode.Size = sizeof(mode);
    FillSignalInfo(mode.TargetVideoSignalInfo.targetVideoSignalInfo, m, false);
    mode.BitsPerComponent = HdrBits();
    return mode;
}

// Con HDR, las versiones 2 de IddCx. El driver remoto fija él mismo la colorimetría del
// monitor (BT.2020, PQ, 10 bits) y el modo de color HDR10: el puesto arranca en HDR sin que
// nadie active "Usar HDR" en la Configuración de la sesión.
static NTSTATUS ApplySeatModeHdr(IDDCX_ADAPTER adapter, IDDCX_MONITOR monitor, const ModeDef& seat, UINT scale)
{
    ModeDef modes[kModeCount + 1];
    UINT preferred = 0;
    UINT n = BuildModes(modes, &preferred);
    IDDCX_TARGET_MODE2 targets[kModeCount + 1];
    for (UINT i = 0; i < n; ++i) targets[i] = TargetMode2(modes[i]);

    IDARG_IN_UPDATEMODES2 um = {};
    um.Reason = IDDCX_UPDATE_REASON_OTHER;
    um.TargetModeCount = n;
    um.pTargetModes = targets;
    NTSTATUS st = IddCxMonitorUpdateModes2(monitor, &um);
    if (!NT_SUCCESS(st))
    {
        Log(L"RemoteIdd: IddCxMonitorUpdateModes2 0x%08X\n", st);
        return st;
    }

    // HDR10 y, si Windows no lo acepta, el puesto en SDR (con pantalla siempre). Lo que pide
    // IddCx (su traza WPP lo dice): en la primera llamada que sale bien, modo + escala + tamaño
    // físico (0x7; 0x0 = sin cambiar el tamaño), y en las siguientes el tamaño ya no; HDR10
    // exige además colorimetría y blanco SDR (0x18); el modo de color tiene que ser explícito.
    struct Attempt { const wchar_t* Name; bool Hdr; IDDCX_DISPLAYCONFIG_MONITOR_COLORMODE Color; };
    static const Attempt kAttempts[] = {
        { L"HDR10", true,  IDDCX_DISPLAYCONFIG_MONITOR_COLORMODE_HDR10 },
        { L"SDR",   false, IDDCX_DISPLAYCONFIG_MONITOR_COLORMODE_SDR },
    };
    AcquireSRWLockExclusive(&g_hdrApplyLock);
    const bool first = g_hdrConfigured != monitor;
    HRESULT hr = E_FAIL;
    for (const auto& a : kAttempts)
    {
        IDDCX_DISPLAYCONFIGPATH2 path = {};
        path.Size = sizeof(path);
        path.Flags = IDDCX_DISPLAYCONFIGPATH2_FLAGS_MODE_VALID
                   | IDDCX_DISPLAYCONFIGPATH2_FLAGS_MONITOR_SCALE_FACTOR_VALID;
        if (first) path.Flags |= IDDCX_DISPLAYCONFIGPATH2_FLAGS_MONITOR_PHYSICAL_SIZE_VALID;
        path.MonitorObject = monitor;
        path.Mode.Position = { 0, 0 };
        path.Mode.Resolution = { seat.Width, seat.Height };
        path.Mode.Rotation = DISPLAYCONFIG_ROTATION_IDENTITY;
        path.Mode.RefreshRate = { seat.VSync, 1 };
        path.Mode.VSyncFreqDivider = 1;
        path.Mode.MonitorColorMode = a.Color;
        path.MonitorScaleFactor = scale;
        path.MonitorPhysicalSize = { 0, 0 };

        if (a.Hdr)
        {
            path.Flags |= IDDCX_DISPLAYCONFIGPATH2_FLAGS_MONITOR_COLORIMETRY_VALID
                        | IDDCX_DISPLAYCONFIGPATH2_FLAGS_MONITOR_SDRWHITELEVEL_VALID;
            path.MonitorSdrWhiteLevel = kHdrSdrWhiteNits;
            // Primarios BT.2020 y blanco D65 en 10 bits (coordenada x 1024), como en un EDID.
            auto& color = path.MonitorColorimetry;
            color.RedPoint = { 725, 299 };
            color.GreenPoint = { 174, 816 };
            color.BluePoint = { 134, 47 };
            color.WhitePoint = { 320, 337 };
            // En diezmilésimas de nit: 1000 nits de pico, 600 a pantalla completa y 0,005 de negro.
            color.MaxLuminance = 1000u * 10000u;
            color.MaxFullFrameLuminance = 600u * 10000u;
            color.MinLuminance = 50;
            color.BitsPerComponent = HdrBits();
            color.Flags = IDDCX_DISPLAYCONFIG_MONITOR_COLORIMETRY_FLAGS_BT2020RGB
                        | IDDCX_DISPLAYCONFIG_MONITOR_COLORIMETRY_FLAGS_ST2084;
        }

        IDARG_IN_ADAPTERDISPLAYCONFIGUPDATE2 upd = {};
        upd.PathCount = 1;
        upd.pPaths = &path;
        hr = IddCxAdapterDisplayConfigUpdate2(adapter, &upd);
        Log(L"RemoteIdd: modo %lux%lu@%lu, escala %u %%, %ls, flags 0x%X (0x%08X)\n",
            seat.Width, seat.Height, seat.VSync, scale, a.Name, static_cast<UINT>(path.Flags), hr);
        if (SUCCEEDED(hr)) break;
    }
    if (SUCCEEDED(hr)) g_hdrConfigured = monitor;
    ReleaseSRWLockExclusive(&g_hdrApplyLock);
    // Con CAN_PROCESS_FP16 IddCx no deja volver a IddCxAdapterDisplayConfigUpdate (versión 1):
    // devuelve STATUS_NOT_SUPPORTED, así que no hay más recurso que el intento SDR de arriba.
    g_modeApplied.store(SUCCEEDED(hr), std::memory_order_relaxed);
    return SUCCEEDED(hr) ? STATUS_SUCCESS : static_cast<NTSTATUS>(hr);
}

// Lleva el modo del puesto a Windows: actualiza la lista de modos del monitor y fija la
// resolución de la sesión. Sin monitor todavía no hace nada (lo hará EvtAdapterInitFinished).
static NTSTATUS ApplySeatModeLocked();
static NTSTATUS ApplySeatMode()
{
    AcquireSRWLockShared(&g_monitorLock);
    NTSTATUS st = ApplySeatModeLocked();
    ReleaseSRWLockShared(&g_monitorLock);
    return st;
}

static NTSTATUS ApplySeatModeLocked()
{
    AcquireSRWLockShared(&g_modeLock);
    IDDCX_ADAPTER adapter = g_adapter;
    IDDCX_MONITOR monitor = g_monitor;
    ModeDef seat = g_seatMode;
    UINT scale = g_seatScale;
    ReleaseSRWLockShared(&g_modeLock);
    if (!adapter || !monitor) return STATUS_SUCCESS;
    if (g_hdr) return ApplySeatModeHdr(adapter, monitor, seat, scale);

    ModeDef modes[kModeCount + 1];
    UINT preferred = 0;
    UINT n = BuildModes(modes, &preferred);
    IDDCX_TARGET_MODE targets[kModeCount + 1];
    for (UINT i = 0; i < n; ++i) targets[i] = TargetMode(modes[i]);

    IDARG_IN_UPDATEMODES um = {};
    um.Reason = IDDCX_UPDATE_REASON_OTHER;
    um.TargetModeCount = n;
    um.pTargetModes = targets;
    NTSTATUS st = IddCxMonitorUpdateModes(monitor, &um);
    if (!NT_SUCCESS(st))
    {
        Log(L"RemoteIdd: IddCxMonitorUpdateModes 0x%08X\n", st);
        return st;
    }

    // En un IDD remoto la resolución de la sesión la fija el driver con este update.
    IDDCX_DISPLAYCONFIGPATH path = {};
    path.Size = sizeof(path);
    path.MonitorObject = monitor;
    path.Position = { 0, 0 };
    path.Resolution = { seat.Width, seat.Height };
    path.Rotation = DISPLAYCONFIG_ROTATION_IDENTITY;
    path.RefreshRate = { seat.VSync, 1 };
    path.VSyncFreqDivider = 1;
    path.MonitorScaleFactor = scale;

    IDARG_IN_ADAPTERDISPLAYCONFIGUPDATE upd = {};
    upd.PathCount = 1;
    upd.pPaths = &path;
    st = IddCxAdapterDisplayConfigUpdate(adapter, &upd);
    g_modeApplied.store(NT_SUCCESS(st), std::memory_order_relaxed);
    Log(L"RemoteIdd: modo %lux%lu@%lu, escala %u %% (0x%08X)\n", seat.Width, seat.Height, seat.VSync, scale, st);
    return st;
}

// En Windows 10, IddCxAdapterDisplayConfigUpdate falla con 0xD0000001 (IddCx no puede mandar
// SET_DISPLAY_CONFIGURATION al kernel) mientras la sesión remota aún no tiene lista su pantalla.
// El RdpIdd de Windows 10 lo reintenta hasta 5 veces esperando 1, 2, 3 y 4 s; aquí igual, en un
// hilo aparte para no bloquear a IddCx.
static DWORD WINAPI ModeRetryThread(LPVOID)
{
    for (DWORD attempt = 1; attempt <= 5; ++attempt)
    {
        if (WaitForSingleObject(g_retryStop, attempt * 1000) == WAIT_OBJECT_0) break;
        if (g_modeApplied.load(std::memory_order_relaxed)) break;
        if (NT_SUCCESS(ApplySeatMode())) break;
    }
    g_retryRunning.store(false, std::memory_order_relaxed);
    return 0;
}

static void ScheduleModeRetry()
{
    bool expected = false;
    if (!g_retryRunning.compare_exchange_strong(expected, true)) return;   // ya hay uno
    if (!g_retryStop) g_retryStop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    else ResetEvent(g_retryStop);
    HANDLE thread = g_retryStop ? CreateThread(nullptr, 0, ModeRetryThread, nullptr, 0, nullptr) : nullptr;
    if (thread) CloseHandle(thread);
    else g_retryRunning.store(false, std::memory_order_relaxed);
}

// ============================================================ SwapChainProcessor
SwapChainProcessor::SwapChainProcessor(IDDCX_SWAPCHAIN swapChain, ComPtr<ID3D11Device> device,
                                       ComPtr<ID3D11DeviceContext> context,
                                       HANDLE newFrameEvent)
    : m_swapChain(swapChain), m_device(device), m_newFrameEvent(newFrameEvent),
      m_publisher(device, std::move(context), 0)
{
    m_terminate = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    // Alta resolución desde Windows 10 1803; si no se puede, uno normal (~15,6 ms de
    // resolución: el frame guardado tarda más en salir, pero sale).
    m_graceTimer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
                                          TIMER_ALL_ACCESS);
    if (!m_graceTimer) m_graceTimer = CreateWaitableTimerW(nullptr, FALSE, nullptr);
    m_thread = CreateThread(nullptr, 0, ThreadProc, this, 0, nullptr);
}

SwapChainProcessor::~SwapChainProcessor()
{
    if (m_terminate) SetEvent(m_terminate);
    if (m_thread) { WaitForSingleObject(m_thread, INFINITE); CloseHandle(m_thread); }
    if (m_terminate) CloseHandle(m_terminate);
    if (m_graceTimer) CloseHandle(m_graceTimer);
}

DWORD CALLBACK SwapChainProcessor::ThreadProc(LPVOID ctx)
{
    // Prioridad multimedia para el hilo de distribución de frames (como el sample).
    DWORD taskIndex = 0;
    HANDLE avrt = AvSetMmThreadCharacteristicsW(L"Distribution", &taskIndex);
    reinterpret_cast<SwapChainProcessor*>(ctx)->Run();
    if (avrt) AvRevertMmThreadCharacteristics(avrt);
    return 0;
}

void SwapChainProcessor::Run()
{
    // B4: no se reintenta aquí. Si el swapchain se pierde (DXGI_ERROR_ACCESS_LOST, cambio
    // de adaptador de render...), al borrarlo IddCx llama a Unassign y vuelve a llamar a
    // Assign con un swapchain y un dispositivo nuevos. Reintentar sobre el viejo no sirve.
    Exit why = RunCore();
    // Solo si lo perdemos nosotros: borrarlo hace que IddCx asigne otro. Con Exit::Terminate
    // nos para IddCx (Unassign o EvtMonitorCleanup al retirar el dispositivo) y es él quien lo
    // destruye; borrarlo aquí espera a IddCx mientras IddCx espera a este hilo. Sospecha del
    // cuelgue del 2026-10-27: el WUDFHost no terminaba y la sesión no se podía cerrar.
    if (why == Exit::SwapChainLost)
    {
        Log(L"RemoteIdd: swapchain perdido; IddCx reasignará uno nuevo\n");
        WdfObjectDelete(reinterpret_cast<WDFOBJECT>(m_swapChain));
    }
    else
        Log(L"RemoteIdd: hilo del swapchain parado por IddCx\n");
    m_swapChain = nullptr;
}

SwapChainProcessor::Exit SwapChainProcessor::RunCore()
{
    ComPtr<IDXGIDevice> dxgiDevice;
    if (FAILED(m_device.As(&dxgiDevice))) return Exit::SwapChainLost;

    IDARG_IN_SWAPCHAINSETDEVICE setDevice = {};
    setDevice.pDevice = dxgiDevice.Get();
    if (FAILED(IddCxSwapChainSetDevice(m_swapChain, &setDevice)))
        return Exit::SwapChainLost;

    // Un frame que encontró la textura ocupada se publica si en 1,5 intervalos de refresco no
    // llega otro: con la pantalla quieta así no se pierde el último, y con frames seguidos el
    // consumidor recibe siempre el más nuevo (publicarlo enseguida le daba frames viejos y subía
    // la latencia cuando el consumidor va justo).
    AcquireSRWLockShared(&g_modeLock);
    DWORD hz = g_seatMode.VSync;
    ReleaseSRWLockShared(&g_modeLock);
    const double pendingGraceMs = hz ? 1500.0 / hz : 25.0;

    m_statsStart = GetTickCount64();
    m_statsWindows = 0;
    for (;;)
    {
        // Con HDR, la versión 2: trae además el espacio de color y el blanco SDR del frame.
        IDXGIResource* surface = nullptr;
        BOOL hwProtected = FALSE;
        UINT64 presentQpc = 0;
        UINT frameNumber = 0;
        LARGE_INTEGER acquireQpc = {};
        HRESULT hr;
        if (g_hdr)
        {
            IDARG_IN_RELEASEANDACQUIREBUFFER2 in2 = {};
            in2.Size = sizeof(in2);
            IDARG_OUT_RELEASEANDACQUIREBUFFER2 out2 = {};
            hr = IddCxSwapChainReleaseAndAcquireBuffer2(m_swapChain, &in2, &out2);
            if (SUCCEEDED(hr))
            {
                QueryPerformanceCounter(&acquireQpc);
                const auto& md = out2.MetaData;
                surface = md.pSurface;
                hwProtected = md.HwProtectedSurface;
                presentQpc = md.PresentDisplayQPCTime;
                frameNumber = md.PresentationFrameNumber;
                if (surface) NoteSurface(surface, static_cast<UINT>(md.SurfaceColorSpace), md.SdrWhiteLevel);
            }
        }
        else
        {
            IDARG_OUT_RELEASEANDACQUIREBUFFER buffer = {};
            hr = IddCxSwapChainReleaseAndAcquireBuffer(m_swapChain, &buffer);
            if (SUCCEEDED(hr))
            {
                surface = buffer.MetaData.pSurface;
                hwProtected = buffer.MetaData.HwProtectedSurface;
                presentQpc = buffer.MetaData.PresentDisplayQPCTime;
            }
        }

        if (hr == E_PENDING)
        {
            LogStatsIfDue();
            // Sin frame nuevo: espera al evento o a terminar (16 ms de margen). Con un frame
            // guardado, también al temporizador de la espera mínima y, cumplida, a que el
            // consumidor suelte la textura (FrameDone). Los timeouts de Wait* van a la resolución
            // del sistema (~15,6 ms): para la espera mínima se usa un temporizador de alta
            // resolución. Al despertar se vuelve arriba: si llegó un frame nuevo, sustituye al
            // guardado.
            HANDLE waits[] = { m_newFrameEvent, m_terminate, nullptr };
            DWORD count = 2;
            if (m_publisher.HasPending())
            {
                double left = pendingGraceMs - m_publisher.PendingAgeMs();
                if (left <= 0)
                {
                    if (m_publisher.FlushPending() == FramePublisher::Result::Published) continue;
                    waits[2] = m_publisher.DoneEvent();
                }
                else if (m_graceTimer)
                {
                    LARGE_INTEGER due;
                    due.QuadPart = -static_cast<LONGLONG>(left * 10000.0) - 1;   // relativo, 100 ns
                    if (SetWaitableTimer(m_graceTimer, &due, 0, nullptr, nullptr, FALSE))
                        waits[2] = m_graceTimer;
                }
                if (waits[2]) count = 3;
            }
            DWORD w = WaitForMultipleObjects(count, waits, FALSE, 16);
            if (w == WAIT_OBJECT_0 + 1) return Exit::Terminate;
            if (w == WAIT_FAILED || (w >= WAIT_ABANDONED_0 && w < WAIT_ABANDONED_0 + count))
                return Exit::SwapChainLost;
            continue;
        }
        if (FAILED(hr))
            return Exit::SwapChainLost;     // DXGI_ERROR_ACCESS_LOST incluido

        // ---- Hay un frame nuevo; el contenido protegido no se copia ----
        LARGE_INTEGER sendStart = {}, sendStop = {};
        QueryPerformanceCounter(&sendStart);
        if (surface && !hwProtected)
            PublishSurface(surface, presentQpc);
        QueryPerformanceCounter(&sendStop);

        // Limitador por llegada: NO esperamos a que Sunshine termine; soltamos el buffer
        // de vuelta a IddCx de inmediato para no frenar la composición de la sesión.
        hr = IddCxSwapChainFinishedProcessingFrame(m_swapChain);
        if (FAILED(hr)) return Exit::SwapChainLost;

        // IddCx 1.10 pide las estadísticas de cada frame ("must have frame statistics reported
        // within 100 frames"). Para nosotros el frame acaba al publicarlo (la copia al puesto).
        if (g_hdr) ReportFrame(frameNumber, acquireQpc.QuadPart, sendStart.QuadPart, sendStop.QuadPart);

        if (WaitForSingleObject(m_terminate, 0) == WAIT_OBJECT_0) return Exit::Terminate;
        LogStatsIfDue();
    }
}

void SwapChainProcessor::PublishSurface(IDXGIResource* surface, UINT64 presentQpc)
{
    // Sin sesión no se publica: con nombres OsmsRidd0* dos puestos se pisarían.
    UINT32 session = g_seatSession.load(std::memory_order_relaxed);
    ComPtr<ID3D11Texture2D> src;
    if (!session || FAILED(surface->QueryInterface(IID_PPV_ARGS(&src)))) return;
    m_publisher.SetSession(session);
    auto r = m_publisher.Publish(src.Get(), presentQpc);
    // Una vez por swapchain: tras un cambio de escritorio (UAC) se ve si volvió.
    if (r == FramePublisher::Result::Published && m_publisher.LastFrameId() == 1)
        Log(L"RemoteIdd: primer frame publicado (sesión %lu)\n", session);
}

void SwapChainProcessor::ReportFrame(UINT frameNumber, UINT64 acquireQpc, UINT64 sendStart, UINT64 sendStop)
{
    // IddCx exige al menos un paso. El nuestro es la copia al puesto (intervalo propio 1).
    IDDCX_FRAME_STATISTICS_STEP steps[2] = {};
    steps[0].Size = sizeof(steps[0]);
    steps[0].Type = IDDCX_FRAME_STATISTICS_STEP_TYPE_DRIVER_DEFINED_START_INTERVAL_1;
    steps[0].QpcTime = sendStart;
    steps[1].Size = sizeof(steps[1]);
    steps[1].Type = IDDCX_FRAME_STATISTICS_STEP_TYPE_DRIVER_DEFINED_END_INTERVAL_1;
    steps[1].QpcTime = sendStop;

    IDARG_IN_REPORTFRAMESTATISTICS in = {};
    auto& fs = in.FrameStatistics;
    fs.FrameProcessingStepsCount = ARRAYSIZE(steps);
    fs.pFrameProcessingStep = steps;
    fs.Size = sizeof(fs);
    fs.PresentationFrameNumber = frameNumber;
    fs.FrameStatus = IDDCX_FRAME_STATUS_COMPLETED;
    fs.FrameSliceTotal = 1;
    fs.CurrentSlice = 0;
    fs.FrameAcquireQpcTime = acquireQpc;
    fs.SendStartQpcTime = sendStart;
    fs.SendStopQpcTime = sendStop;
    fs.ProcessedPixelCount = m_framePixels;
    fs.FrameSizeInBytes = m_frameBytes ? m_frameBytes : 1;
    NTSTATUS st = IddCxSwapChainReportFrameStatistics(m_swapChain, &in);
    if (!NT_SUCCESS(st) && !m_reportFailed)
    {
        m_reportFailed = true;          // una vez por swapchain: no llenar el log a 60 fps
        Log(L"RemoteIdd: IddCxSwapChainReportFrameStatistics 0x%08X\n", st);
    }
}

// Formato DXGI (10 = FP16, 24 = 10 bits, 87 = BGRA de 8) y espacio de color (0 = sRGB,
// 1 = scRGB lineal, 12 = HDR10 PQ) de los frames: se registra al empezar y cuando cambia.
void SwapChainProcessor::NoteSurface(IDXGIResource* surface, UINT colorSpace, UINT sdrWhiteLevel)
{
    ComPtr<ID3D11Texture2D> tex;
    D3D11_TEXTURE2D_DESC desc = {};
    if (SUCCEEDED(surface->QueryInterface(IID_PPV_ARGS(&tex)))) tex->GetDesc(&desc);
    UINT format = static_cast<UINT>(desc.Format);
    // Para las estadísticas del frame (IddCx exige tamaño en bytes distinto de cero): lo que se
    // copia al puesto, 8 bytes por píxel en FP16 y 4 en los formatos de 8 y 10 bits.
    m_framePixels = desc.Width * desc.Height;
    m_frameBytes = m_framePixels * (desc.Format == DXGI_FORMAT_R16G16B16A16_FLOAT ? 8u : 4u);
    if (format == m_lastFormat && colorSpace == m_lastColorSpace) return;
    m_lastFormat = format;
    m_lastColorSpace = colorSpace;
    Log(L"RemoteIdd: frames en formato DXGI %u, espacio de color %u, blanco SDR %u nits\n",
        format, colorSpace, sdrWhiteLevel);
}

// Cada 5 s, cuántos frames se publicaron y cuántos encontraron la textura ocupada por el
// consumidor (Sunshine): los que salieron tras una espera corta y los que hubo que apartar. Se
// escribe durante los primeros 30 s de cada swapchain (para ver el arranque) y después solo si
// alguno la encontró ocupada: con todo bien, el log no crece.
void SwapChainProcessor::LogStatsIfDue()
{
    constexpr ULONGLONG kWindowMs = 5000;
    constexpr UINT kStartupWindows = 6;
    ULONGLONG now = GetTickCount64();
    if (now - m_statsStart < kWindowMs) return;
    m_statsStart = now;
    ++m_statsWindows;

    auto s = m_publisher.TakeStats();
    if (s.Published == 0 && s.Deferred == 0) return;
    if (m_statsWindows > kStartupWindows && s.Deferred == 0 && s.Waited == 0) return;
    Log(L"RemoteIdd: 5 s: %llu publicados (%llu tras esperar a la textura, máx %.2f ms), "
        L"%llu apartados con la textura ocupada (%llu publicados después, %llu sustituidos por otro; "
        L"espera máx %.1f ms)\n",
        s.Published, s.Waited, s.MaxWaitMs, s.Deferred, s.Recovered, s.Superseded, s.MaxDeferMs);
}

// ============================================================ IddCx: adaptador
NTSTATUS EvtAdapterInitFinished(IDDCX_ADAPTER adapter, const IDARG_IN_ADAPTER_INIT_FINISHED* args)
{
    Log(L"RemoteIdd: AdapterInitFinished 0x%08X\n", args->AdapterInitStatus);
    if (!NT_SUCCESS(args->AdapterInitStatus)) return args->AdapterInitStatus;

    auto* ac = WdfObjectGet_AdapterContext(adapter);

    // Sin EDID (descripción vacía): IddCx usará EvtMonitorGetDefaultModes.
    IDDCX_MONITOR_INFO info = {};
    info.Size = sizeof(info);
    info.MonitorType = DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INDIRECT_WIRED;
    info.ConnectorIndex = 0;
    info.MonitorDescription.Size = sizeof(info.MonitorDescription);
    info.MonitorDescription.Type = IDDCX_MONITOR_DESCRIPTION_TYPE_EDID;
    info.MonitorDescription.DataSize = 0;
    info.MonitorDescription.pData = nullptr;
    // Container id fijo: el puesto es siempre el mismo "monitor" para Windows.
    info.MonitorContainerId = { 0x6f1c2a4e, 0x8b3d, 0x4f5a, { 0x9e, 0x21, 0x7c, 0x44, 0xd0, 0x1b, 0x5a, 0x83 } };

    WDF_OBJECT_ATTRIBUTES attr;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attr, MonitorContext);
    attr.EvtCleanupCallback = EvtMonitorCleanup;

    IDARG_IN_MONITORCREATE mcIn = {};
    mcIn.ObjectAttributes = &attr;
    mcIn.pMonitorInfo = &info;

    IDARG_OUT_MONITORCREATE mcOut = {};
    NTSTATUS st = IddCxMonitorCreate(adapter, &mcIn, &mcOut);
    if (!NT_SUCCESS(st)) { Log(L"RemoteIdd: IddCxMonitorCreate 0x%08X\n", st); return st; }

    auto* mc = WdfObjectGet_MonitorContext(mcOut.MonitorObject);
    mc->Monitor = mcOut.MonitorObject;
    mc->Owner = ac;

    IDARG_OUT_MONITORARRIVAL arrival = {};
    st = IddCxMonitorArrival(mcOut.MonitorObject, &arrival);
    if (!NT_SUCCESS(st)) { Log(L"RemoteIdd: IddCxMonitorArrival 0x%08X\n", st); return st; }

    AcquireSRWLockExclusive(&g_modeLock);
    g_adapter = adapter;
    g_monitor = mcOut.MonitorObject;
    ReleaseSRWLockExclusive(&g_modeLock);

    // Modo del cliente si el proveedor ya lo envió; si no, kDefaultConfig hasta el IOCTL.
    // Un fallo aquí no debe hacer fallar la inicialización: IddCx mataría el WUDFHost
    // (problema 8 de UMDF) y Terminal Services cortaría el puesto con 0x11. Se reintenta.
    if (!NT_SUCCESS(ApplySeatMode())) ScheduleModeRetry();
    return STATUS_SUCCESS;
}

NTSTATUS EvtAdapterCommitModes(IDDCX_ADAPTER, const IDARG_IN_COMMITMODES*)
{
    // Aceptamos la configuración de modos propuesta por el SO sin cambios.
    return STATUS_SUCCESS;
}

// ============================================================ IddCx: monitor / modos
NTSTATUS EvtParseMonitorDescription(const IDARG_IN_PARSEMONITORDESCRIPTION* in,
                                    IDARG_OUT_PARSEMONITORDESCRIPTION* out)
{
    // No se entrega EDID, pero si el SO llegara a pedirlo se responde con la misma lista.
    ModeDef modes[kModeCount + 1];
    UINT preferred = 0;
    UINT n = BuildModes(modes, &preferred);
    out->MonitorModeBufferOutputCount = n;
    out->PreferredMonitorModeIdx = preferred;
    if (in->MonitorModeBufferInputCount < n)
        return in->MonitorModeBufferInputCount > 0 ? STATUS_BUFFER_TOO_SMALL : STATUS_SUCCESS;

    for (UINT i = 0; i < n; ++i)
        in->pMonitorModes[i] = MonitorMode(modes[i], IDDCX_MONITOR_MODE_ORIGIN_MONITORDESCRIPTOR);
    return STATUS_SUCCESS;
}

NTSTATUS EvtMonitorGetDefaultModes(IDDCX_MONITOR, const IDARG_IN_GETDEFAULTDESCRIPTIONMODES* in,
                                   IDARG_OUT_GETDEFAULTDESCRIPTIONMODES* out)
{
    ModeDef modes[kModeCount + 1];
    UINT preferred = 0;
    UINT n = BuildModes(modes, &preferred);
    out->DefaultMonitorModeBufferOutputCount = n;
    out->PreferredMonitorModeIdx = preferred;
    if (in->DefaultMonitorModeBufferInputCount < n)
        return in->DefaultMonitorModeBufferInputCount > 0 ? STATUS_BUFFER_TOO_SMALL : STATUS_SUCCESS;

    for (UINT i = 0; i < n; ++i)
        in->pDefaultMonitorModes[i] = MonitorMode(modes[i], IDDCX_MONITOR_MODE_ORIGIN_DRIVER);
    return STATUS_SUCCESS;
}

NTSTATUS EvtMonitorQueryTargetModes(IDDCX_MONITOR, const IDARG_IN_QUERYTARGETMODES* in,
                                    IDARG_OUT_QUERYTARGETMODES* out)
{
    ModeDef modes[kModeCount + 1];
    UINT preferred = 0;
    UINT n = BuildModes(modes, &preferred);
    out->TargetModeBufferOutputCount = n;
    if (in->TargetModeBufferInputCount < n)
        return in->TargetModeBufferInputCount > 0 ? STATUS_BUFFER_TOO_SMALL : STATUS_SUCCESS;

    for (UINT i = 0; i < n; ++i)
        in->pTargetModes[i] = TargetMode(modes[i]);
    return STATUS_SUCCESS;
}

// ============================================================ IddCx 1.10: HDR
// Solo se registran si g_hdr. Windows deduce qué modos admiten HDR de lo que dice
// EvtAdapterQueryTargetInfo; la colorimetría del monitor la fija ApplySeatModeHdr.
NTSTATUS EvtAdapterQueryTargetInfo(IDDCX_ADAPTER, IDARG_IN_QUERYTARGET_INFO*, IDARG_OUT_QUERYTARGET_INFO* out)
{
    // El "monitor" es Sunshine: recibe el frame tal cual (FP16 incluido) y convierte él.
    out->TargetCaps = IDDCX_TARGET_CAPS_WIDE_COLOR_SPACE | IDDCX_TARGET_CAPS_HIGH_COLOR_SPACE;
    out->DitheringSupport = {};
    out->DitheringSupport.Rgb = IDDCX_BITS_PER_COMPONENT_10;
    return STATUS_SUCCESS;
}

NTSTATUS EvtAdapterCommitModes2(IDDCX_ADAPTER, const IDARG_IN_COMMITMODES2* in)
{
    // Se acepta lo que propone Windows; se registra para ver si el puesto quedó en HDR.
    for (UINT i = 0; i < in->PathCount; ++i)
    {
        const auto& p = in->pPaths[i];
        if (!(p.Flags & IDDCX_PATH_FLAGS_ACTIVE)) continue;
        Log(L"RemoteIdd: modo confirmado %ux%u, color %u (1 SDR, 2 HDR10, 3 SDR WCG), bits RGB 0x%X\n",
            p.TargetVideoSignalInfo.activeSize.cx, p.TargetVideoSignalInfo.activeSize.cy,
            static_cast<unsigned>(p.WireFormatInfo.ColorSpace),
            static_cast<unsigned>(p.WireFormatInfo.BitsPerComponent.Rgb));
    }
    return STATUS_SUCCESS;
}

NTSTATUS EvtParseMonitorDescription2(const IDARG_IN_PARSEMONITORDESCRIPTION2* in,
                                     IDARG_OUT_PARSEMONITORDESCRIPTION* out)
{
    ModeDef modes[kModeCount + 1];
    UINT preferred = 0;
    UINT n = BuildModes(modes, &preferred);
    out->MonitorModeBufferOutputCount = n;
    out->PreferredMonitorModeIdx = preferred;
    if (in->MonitorModeBufferInputCount < n)
        return in->MonitorModeBufferInputCount > 0 ? STATUS_BUFFER_TOO_SMALL : STATUS_SUCCESS;

    for (UINT i = 0; i < n; ++i)
        in->pMonitorModes[i] = MonitorMode2(modes[i], IDDCX_MONITOR_MODE_ORIGIN_MONITORDESCRIPTOR);
    return STATUS_SUCCESS;
}

NTSTATUS EvtMonitorQueryTargetModes2(IDDCX_MONITOR, const IDARG_IN_QUERYTARGETMODES2* in,
                                     IDARG_OUT_QUERYTARGETMODES* out)
{
    ModeDef modes[kModeCount + 1];
    UINT preferred = 0;
    UINT n = BuildModes(modes, &preferred);
    out->TargetModeBufferOutputCount = n;
    if (in->TargetModeBufferInputCount < n)
        return in->TargetModeBufferInputCount > 0 ? STATUS_BUFFER_TOO_SMALL : STATUS_SUCCESS;

    for (UINT i = 0; i < n; ++i)
        in->pTargetModes[i] = TargetMode2(modes[i]);
    return STATUS_SUCCESS;
}

NTSTATUS EvtMonitorSetGammaRamp(IDDCX_MONITOR, const IDARG_IN_SET_GAMMARAMP*)
{
    // No hay pantalla física que ajustar: la gamma la aplica el cliente.
    return STATUS_SUCCESS;
}

NTSTATUS EvtMonitorSetDefaultHdrMetaData(IDDCX_MONITOR, const IDARG_IN_MONITOR_SET_DEFAULT_HDR_METADATA* in)
{
    // Según iddcx.h, a los drivers remotos no les llegan: se usan los metadatos del cliente.
    Log(L"RemoteIdd: metadatos HDR por defecto (tipo %u)\n", static_cast<unsigned>(in->Type));
    return STATUS_SUCCESS;
}

NTSTATUS EvtMonitorAssignSwapChain(IDDCX_MONITOR monitor, const IDARG_IN_SETSWAPCHAIN* in)
{
    auto* mc = WdfObjectGet_MonitorContext(monitor);

    // Abrimos el adaptador de render que indica IddCx y creamos el dispositivo D3D11.
    // Un fallo aquí hace fallar la topología de la sesión ("Failed to apply topology" en el
    // DispBroker de su dwm) y Windows retira la pantalla del puesto: se registra cada paso.
    ComPtr<IDXGIFactory5> factory;
    HRESULT hr = CreateDXGIFactory2(0, IID_PPV_ARGS(&factory));
    ComPtr<IDXGIAdapter1> adapter;
    if (SUCCEEDED(hr)) hr = factory->EnumAdapterByLuid(in->RenderAdapterLuid, IID_PPV_ARGS(&adapter));
    ComPtr<ID3D11Device> d3d; ComPtr<ID3D11DeviceContext> ctx;
    if (SUCCEEDED(hr))
        hr = D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr,
                               D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0,
                               D3D11_SDK_VERSION, &d3d, nullptr, &ctx);
    if (FAILED(hr))
    {
        Log(L"RemoteIdd: no se pudo usar el adaptador de render %08X:%08X (0x%08X)\n",
            in->RenderAdapterLuid.HighPart, in->RenderAdapterLuid.LowPart, hr);
        // Como el RdpIdd de Windows: se pide WARP como adaptador de render y Windows vuelve a
        // asignar el swapchain con él.
        ComPtr<IDXGIAdapter1> warp;
        DXGI_ADAPTER_DESC1 desc = {};
        if (factory && SUCCEEDED(factory->EnumWarpAdapter(IID_PPV_ARGS(&warp))) &&
            SUCCEEDED(warp->GetDesc1(&desc)) && mc->Owner && mc->Owner->Adapter &&
            (desc.AdapterLuid.LowPart != in->RenderAdapterLuid.LowPart ||
             desc.AdapterLuid.HighPart != in->RenderAdapterLuid.HighPart))
        {
            IDARG_IN_ADAPTERSETRENDERADAPTER render = {};
            render.PreferredRenderAdapter = desc.AdapterLuid;
            IddCxAdapterSetRenderAdapter(mc->Owner->Adapter, &render);
            Log(L"RemoteIdd: se pide WARP (%08X:%08X) como adaptador de render\n",
                desc.AdapterLuid.HighPart, desc.AdapterLuid.LowPart);
        }
        return STATUS_UNSUCCESSFUL;
    }

    Log(L"RemoteIdd: swapchain asignado (adaptador %08X:%08X)\n",
        in->RenderAdapterLuid.HighPart, in->RenderAdapterLuid.LowPart);
    // A1: un solo procesador por monitor; Unassign o EvtMonitorCleanup lo liberan.
    delete mc->Processor;
    mc->Processor = new (std::nothrow) SwapChainProcessor(
        in->hSwapChain, d3d, ctx, in->hNextSurfaceAvailable);
    return mc->Processor ? STATUS_SUCCESS : STATUS_NO_MEMORY;
}

NTSTATUS EvtMonitorUnassignSwapChain(IDDCX_MONITOR monitor)
{
    // El destructor para el hilo, borra el swapchain y cierra los objetos compartidos.
    auto* mc = WdfObjectGet_MonitorContext(monitor);
    delete mc->Processor;
    mc->Processor = nullptr;
    return STATUS_SUCCESS;
}

void EvtMonitorCleanup(WDFOBJECT object)
{
    auto* mc = WdfObjectGet_MonitorContext(object);
    delete mc->Processor;
    mc->Processor = nullptr;

    if (g_retryStop) SetEvent(g_retryStop);
    AcquireSRWLockExclusive(&g_monitorLock);
    AcquireSRWLockExclusive(&g_modeLock);
    if (g_monitor == mc->Monitor) g_monitor = nullptr;
    if (g_hdrConfigured == mc->Monitor) g_hdrConfigured = nullptr;   // nadie lo usa: monitorLock exclusivo
    ReleaseSRWLockExclusive(&g_modeLock);
    ReleaseSRWLockExclusive(&g_monitorLock);
}

// ============================================================ WDF: device add
NTSTATUS EvtDeviceAdd(WDFDRIVER, PWDFDEVICE_INIT deviceInit)
{
    // A2: IddCxCheckOsFeatureSupport no existe hasta IddCx 1.11; con la base 1.4 no aplica.

    // HDR de la sesión: hay que saberlo antes de configurar IddCx (SeatFromDevice va después,
    // porque necesita el dispositivo para leer el id de instancia).
    g_seatHdr = ReadSeatValue(L"OsmsHdr") == 1;
    g_hdr = g_seatHdr && HdrApiAvailable();

    // --- Inicializar el device para IddCx ---
    IDD_CX_CLIENT_CONFIG cfg;
    IDD_CX_CLIENT_CONFIG_INIT(&cfg);
    cfg.EvtIddCxAdapterInitFinished              = EvtAdapterInitFinished;
    cfg.EvtIddCxAdapterCommitModes               = EvtAdapterCommitModes;
    cfg.EvtIddCxParseMonitorDescription          = EvtParseMonitorDescription;
    cfg.EvtIddCxMonitorGetDefaultDescriptionModes= EvtMonitorGetDefaultModes;
    cfg.EvtIddCxMonitorQueryTargetModes          = EvtMonitorQueryTargetModes;
    cfg.EvtIddCxMonitorAssignSwapChain           = EvtMonitorAssignSwapChain;
    cfg.EvtIddCxMonitorUnassignSwapChain         = EvtMonitorUnassignSwapChain;
    cfg.EvtIddCxDeviceIoControl                  = EvtDeviceIoControl;
    if (g_hdr)
    {
        // Con CAN_PROCESS_FP16 (ver EvtDeviceD0Entry) IddCx exige todos estos.
        cfg.EvtIddCxAdapterQueryTargetInfo        = EvtAdapterQueryTargetInfo;
        cfg.EvtIddCxAdapterCommitModes2           = EvtAdapterCommitModes2;
        cfg.EvtIddCxParseMonitorDescription2      = EvtParseMonitorDescription2;
        cfg.EvtIddCxMonitorQueryTargetModes2      = EvtMonitorQueryTargetModes2;
        cfg.EvtIddCxMonitorSetGammaRamp           = EvtMonitorSetGammaRamp;
        cfg.EvtIddCxMonitorSetDefaultHdrMetaData  = EvtMonitorSetDefaultHdrMetaData;
    }

    NTSTATUS st = IddCxDeviceInitConfig(deviceInit, &cfg);
    if (!NT_SUCCESS(st)) { Log(L"RemoteIdd: IddCxDeviceInitConfig 0x%08X\n", st); return st; }

    WDF_PNPPOWER_EVENT_CALLBACKS pnp;
    WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&pnp);
    pnp.EvtDeviceD0Entry = EvtDeviceD0Entry;
    WdfDeviceInitSetPnpPowerEventCallbacks(deviceInit, &pnp);

    WDF_OBJECT_ATTRIBUTES devAttr;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&devAttr, DeviceContext);

    WDFDEVICE device = nullptr;
    st = WdfDeviceCreate(&deviceInit, &devAttr, &device);
    if (!NT_SUCCESS(st)) { Log(L"RemoteIdd: WdfDeviceCreate 0x%08X\n", st); return st; }
    SeatFromDevice(device);

    // Interfaz para que el proveedor encuentre el dispositivo por su id de instancia
    // (IWRdsWddmIddProps1) y le mande la sesión.
    st = WdfDeviceCreateDeviceInterface(device, &REMOTEIDD_INTERFACE_GUID, nullptr);
    if (!NT_SUCCESS(st)) { Log(L"RemoteIdd: WdfDeviceCreateDeviceInterface 0x%08X\n", st); return st; }

    // El adaptador se crea en D0Entry, como en el sample de Microsoft.
    st = IddCxDeviceInitialize(device);
    Log(L"RemoteIdd: EvtDeviceAdd (IddCxDeviceInitialize) 0x%08X\n", st);
    return st;
}

void EvtDeviceIoControl(WDFDEVICE, WDFREQUEST request, size_t, size_t inputLength, ULONG code)
{
    NTSTATUS st = STATUS_INVALID_DEVICE_REQUEST;
    bool modeChanged = false;
    if (code != IOCTL_RDPIDD_COMMAND && code != IOCTL_REMOTEIDD_SET_SESSION)
        Log(L"RemoteIdd: IOCTL 0x%08X desconocido (%zu bytes), rechazado\n", code, inputLength);
    if (code == IOCTL_RDPIDD_COMMAND)
    {
        // Windows 10: el servicio de gráficos de Terminal Services habla con el IDD de la sesión
        // como con su RdpIdd (canal de órdenes en memoria compartida para mandar la imagen por
        // RDP). El puesto no necesita esa imagen (Sunshine la toma de SharedFrame.h), pero un
        // error aquí corta la sesión (0x12): se aceptan todas sin hacer nada.
        const ULONG* in = nullptr;
        size_t length = 0;
        ULONG opcode = 0;
        if (inputLength >= 3 * sizeof(ULONG) &&
            NT_SUCCESS(WdfRequestRetrieveInputBuffer(request, 3 * sizeof(ULONG),
                                                     reinterpret_cast<PVOID*>(const_cast<ULONG**>(&in)), &length)))
            opcode = in[2];
        if (opcode != RDPIDD_OPCODE_FRAME_MARKER)
            Log(L"RemoteIdd: orden 0x%X de Terminal Services (Windows 10), aceptada\n", opcode);
        WdfRequestComplete(request, STATUS_SUCCESS);
        return;
    }
    if (code == IOCTL_REMOTEIDD_SET_SESSION)
    {
        REMOTEIDD_SET_SESSION* in = nullptr;
        size_t length = 0;
        st = STATUS_INVALID_PARAMETER;
        if (inputLength >= REMOTEIDD_SET_SESSION_V1_SIZE &&
            NT_SUCCESS(WdfRequestRetrieveInputBuffer(request, REMOTEIDD_SET_SESSION_V1_SIZE,
                                                     reinterpret_cast<PVOID*>(&in), &length)) &&
            (in->Version == 1 || in->Version == 2) && in->SessionId != 0)
        {
            g_seatSession.store(in->SessionId, std::memory_order_relaxed);
            Log(L"RemoteIdd: sesión del puesto %lu\n", in->SessionId);
            KeepSharedObjects(in->SessionId);

            // v2: modo del cliente. Fuera de rango o 0 = se mantiene el valor actual.
            if (in->Version >= 2 && length >= sizeof(REMOTEIDD_SET_SESSION))
            {
                AcquireSRWLockExclusive(&g_modeLock);
                ModeDef before = g_seatMode;
                if (in->Width >= 640 && in->Width <= 7680 && in->Height >= 480 && in->Height <= 4320)
                {
                    g_seatMode.Width = in->Width;
                    g_seatMode.Height = in->Height;
                }
                if (in->RefreshHz >= kMinHz && in->RefreshHz <= kMaxHz)
                    g_seatMode.VSync = in->RefreshHz;
                modeChanged = !SameMode(before, g_seatMode);
                ReleaseSRWLockExclusive(&g_modeLock);
            }
            st = STATUS_SUCCESS;
        }
    }
    WdfRequestComplete(request, st);
    // Solo si el modo cambia o aún no se pudo aplicar: OpenStreamMS deja el modo en el registro
    // antes de conectar, así que lo normal es que el monitor ya lo tenga.
    if (NT_SUCCESS(st) && (modeChanged || !g_modeApplied.load(std::memory_order_relaxed)))
        if (!NT_SUCCESS(ApplySeatMode())) ScheduleModeRetry();
}

NTSTATUS EvtDeviceD0Entry(WDFDEVICE device, WDF_POWER_DEVICE_STATE)
{
    auto* dc = WdfObjectGet_DeviceContext(device);
    if (dc->Adapter) return STATUS_SUCCESS;     // ya creado en un D0Entry anterior
    Log(L"RemoteIdd: D0Entry, creando el adaptador\n");

    // --- Crear el adaptador IddCx como DRIVER DE SESIÓN REMOTA ---
    WDF_OBJECT_ATTRIBUTES adAttr;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&adAttr, AdapterContext);

    IDDCX_ENDPOINT_VERSION version = {};
    version.Size = sizeof(version);
    version.MajorVer = 0;
    version.MinorVer = 1;

    IDDCX_ADAPTER_CAPS caps = {};
    caps.Size = sizeof(caps);

    // ⭐ Diferencia clave del caso remoto (ambos flags obligatorios):
    caps.Flags = static_cast<IDDCX_ADAPTER_FLAGS>(
                 IDDCX_ADAPTER_FLAGS_REMOTE_SESSION_DRIVER   // es un driver de sesión remota
               | IDDCX_ADAPTER_FLAGS_USE_SMALLEST_MODE);     // obligatorio en IDD remotos
    // HDR: el swapchain puede llegar en FP16 (scRGB). Solo en las sesiones que lo piden, para
    // que las demás sigan exactamente igual que antes.
    // Sin EDID, IddCx sacaba los modos del monitor de EvtMonitorGetDefaultModes (versión 1, que
    // equivale a 8 bits) y Windows dejaba el puesto en SDR aunque se pidiera HDR10: HDR exige
    // 10 bits (o tramado) también en el monitor. Con REMOTE_ALL_TARGET_MODES_MONITOR_COMPATIBLE
    // (solo drivers remotos) los modos del monitor son los de destino, que ya dicen 8 y 10 bits.
    if (g_hdr)
        caps.Flags |= IDDCX_ADAPTER_FLAGS_CAN_PROCESS_FP16
                    | IDDCX_ADAPTER_FLAGS_REMOTE_ALL_TARGET_MODES_MONITOR_COMPATIBLE;

    caps.MaxMonitorsSupported = 1;
    caps.EndPointDiagnostics.Size = sizeof(caps.EndPointDiagnostics);
    caps.EndPointDiagnostics.GammaSupport = IDDCX_FEATURE_IMPLEMENTATION_NONE;
    // NETWORK_OTHER (9) está en iddcx.h 1.4, pero el IddCx de Windows 11 26100 lo rechaza en
    // IddCxAdapterInitAsync ("Invalid IDDCX_TRANSMISSION_TYPE, value 9" → 0xC000000D). Solo es
    // telemetría: OTHER.
    caps.EndPointDiagnostics.TransmissionType = IDDCX_TRANSMISSION_TYPE_OTHER;
    caps.EndPointDiagnostics.pEndPointFriendlyName = L"OpenStreamMS Remote Seat";
    caps.EndPointDiagnostics.pEndPointModelName = L"RemoteIdd";
    caps.EndPointDiagnostics.pEndPointManufacturerName = L"OpenStreamMS";
    caps.EndPointDiagnostics.pHardwareVersion = &version;
    caps.EndPointDiagnostics.pFirmwareVersion = &version;

    IDARG_IN_ADAPTER_INIT initIn = {};
    initIn.WdfDevice = device;
    initIn.pCaps = &caps;
    initIn.ObjectAttributes = &adAttr;

    IDARG_OUT_ADAPTER_INIT initOut = {};

    // ⚠️⚠️ AQUÍ ES DONDE EL SPIKE SE DETIENE EN LA PRÁCTICA ⚠️⚠️
    // Esta llamada FALLA si el dispositivo no lo creó la pila de escritorio remoto. Con
    // el RDP estándar de Windows nunca se cumple, porque el que atiende la sesión es el
    // RdpIdd de Microsoft, no este driver. Requiere un proveedor de protocolo RDS propio
    // (equivalente a DuoRds.dll) que haga que Windows cargue ESTE IddCx para la sesión.
    NTSTATUS st = IddCxAdapterInitAsync(&initIn, &initOut);
    if (!NT_SUCCESS(st))
    {
        Log(L"RemoteIdd: IddCxAdapterInitAsync 0x%08X\n", st);
        return st;
    }

    auto* ac = WdfObjectGet_AdapterContext(initOut.AdapterObject);
    ac->Adapter = initOut.AdapterObject;
    dc->Adapter = initOut.AdapterObject;
    return STATUS_SUCCESS;
}

} // namespace osms::ridd

// ============================================================ DriverEntry
extern "C" DRIVER_INITIALIZE DriverEntry;

extern "C" NTSTATUS DriverEntry(PDRIVER_OBJECT driverObject, PUNICODE_STRING registryPath)
{
    WDF_DRIVER_CONFIG config;
    WDF_DRIVER_CONFIG_INIT(&config, osms::ridd::EvtDeviceAdd);

    WDF_OBJECT_ATTRIBUTES attr;
    WDF_OBJECT_ATTRIBUTES_INIT(&attr);

    return WdfDriverCreate(driverObject, registryPath, &attr, &config, WDF_NO_HANDLE);
}
