// Driver.cpp — OsmsConsoleDisplay: pantalla virtual de la CONSOLA para OpenStreamMS.
//
// Cuando un puesto ocupa una parte del monitor principal, la consola se queda con otra parte con
// esta pantalla, del tamaño de esa parte: su escritorio y su barra de tareas miden lo mismo. La
// pinta en el monitor físico un presentador de OpenStreamMS (captura por Desktop Duplication),
// así que el driver no entrega frames a nadie: solo consume el swapchain para que DWM componga.
//
// Driver IddCx de consola (no de sesión remota, al contrario que RemoteIdd), raíz
// (ROOT\OsmsConsoleDisplay). Sin pantalla hasta que OpenStreamMS la pide (ConsoleDisplayIoctl.h),
// con un único modo, el pedido, para que Windows no pueda elegir otro. Un perro guardián la
// quita si OpenStreamMS deja de dar señales: la consola vuelve sola a su monitor.
//
// Estructura basada en el sample Windows-driver-samples/video/IndirectDisplay (MIT) y en
// Native\RemoteIdd. No escribe registro; el único fichero es el log de diagnóstico, y solo si
// install.ps1 lo ha creado.

#include <windows.h>
#include <bugcodes.h>
#include <wudfwdm.h>
#include <wdf.h>
#include <iddcx.h>
#include <initguid.h>

#include <dxgi1_5.h>
#include <d3d11_2.h>
#include <avrt.h>
#include <wrl.h>

#include <cstdio>
#include <new>
#include <utility>

#include "ConsoleDisplayIoctl.h"

using Microsoft::WRL::ComPtr;

namespace osms::cdisp {

// ------------------------------------------------------------------ log
// Además de OutputDebugString, se añade a %ProgramData%\OpenStreamMS\console-display-driver.log
// si existe: lo crea install.ps1 con escritura para LOCAL SERVICE (la cuenta del WUDFHost).
static void Log(const wchar_t* fmt, ...)
{
    wchar_t buf[256];
    va_list args;
    va_start(args, fmt);
    _vsnwprintf_s(buf, _TRUNCATE, fmt, args);
    va_end(args);
    OutputDebugStringW(buf);

    wchar_t path[MAX_PATH];
    if (!ExpandEnvironmentStringsW(L"%ProgramData%\\OpenStreamMS\\console-display-driver.log", path, MAX_PATH))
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

// ------------------------------------------------------------------ estado
struct ModeDef { DWORD Width, Height, VSync; };

class SwapChainProcessor;

struct DeviceContext { IDDCX_ADAPTER Adapter = nullptr; };
WDF_DECLARE_CONTEXT_TYPE(DeviceContext);

struct MonitorContext
{
    IDDCX_MONITOR       Monitor = nullptr;
    SwapChainProcessor* Processor = nullptr;
};
WDF_DECLARE_CONTEXT_TYPE(MonitorContext);

// Modo de la pantalla: lo leen las llamadas de IddCx (lectura breve, g_modeLock compartido).
static SRWLOCK g_modeLock = SRWLOCK_INIT;
static ModeDef g_mode = { 1920, 1080, 60 };

// ADD, REMOVE y el perro guardián se ordenan con g_opLock. Nunca se tiene g_modeLock mientras
// se llama a IddCx: IddCxMonitorArrival pide los modos (g_modeLock) antes de volver.
static SRWLOCK g_opLock = SRWLOCK_INIT;
static IDDCX_ADAPTER g_adapter = nullptr;     // listo tras EvtAdapterInitFinished
static IDDCX_MONITOR g_monitor = nullptr;     // la pantalla, si hay
static ULONGLONG g_lastPing = 0;
static DWORD g_watchdogMs = 0;

static HANDLE g_watchdogThread = nullptr;
static HANDLE g_watchdogStop = nullptr;

// ------------------------------------------------------------------ modos
// Antes de Windows 11 24H2, IddCx rechaza modos con la frecuencia horizontal (Hz × alto) por
// encima de 1 MHz: se baja la frecuencia lo justo.
static DWORD ClampHz(DWORD hz, DWORD height)
{
    constexpr DWORD kMaxHSync = 1000000;
    if (static_cast<ULONGLONG>(hz) * height > kMaxHSync) hz = kMaxHSync / height;
    return hz < OSMS_CD_MIN_HZ ? OSMS_CD_MIN_HZ : hz;
}

static ModeDef CurrentMode()
{
    AcquireSRWLockShared(&g_modeLock);
    ModeDef m = g_mode;
    ReleaseSRWLockShared(&g_modeLock);
    return m;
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

// ------------------------------------------------------------------ swapchain
// Consume los frames que compone DWM: sin esto la pantalla se queda quieta y Desktop Duplication
// no ve cambios. No copia nada; el presentador de OpenStreamMS captura la pantalla por su cuenta.
class SwapChainProcessor
{
public:
    SwapChainProcessor(IDDCX_SWAPCHAIN swapChain, ComPtr<ID3D11Device> device, HANDLE newFrameEvent)
        : m_swapChain(swapChain), m_device(std::move(device)), m_newFrameEvent(newFrameEvent)
    {
        m_terminate = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        m_thread = CreateThread(nullptr, 0, ThreadProc, this, 0, nullptr);
    }

    ~SwapChainProcessor()
    {
        if (m_terminate) SetEvent(m_terminate);
        if (m_thread) { WaitForSingleObject(m_thread, INFINITE); CloseHandle(m_thread); }
        if (m_terminate) CloseHandle(m_terminate);
    }

    SwapChainProcessor(const SwapChainProcessor&) = delete;
    SwapChainProcessor& operator=(const SwapChainProcessor&) = delete;

private:
    enum class Exit { Terminate, SwapChainLost };

    static DWORD CALLBACK ThreadProc(LPVOID ctx)
    {
        DWORD taskIndex = 0;
        HANDLE avrt = AvSetMmThreadCharacteristicsW(L"Distribution", &taskIndex);
        static_cast<SwapChainProcessor*>(ctx)->Run();
        if (avrt) AvRevertMmThreadCharacteristics(avrt);
        return 0;
    }

    void Run()
    {
        // Si lo perdemos nosotros, borrarlo hace que IddCx asigne otro. Si nos para IddCx
        // (Unassign o retirada del monitor) es él quien lo destruye (ver RemoteIdd).
        if (RunCore() == Exit::SwapChainLost)
        {
            Log(L"ConsoleDisplay: swapchain perdido; IddCx reasignará uno nuevo\n");
            WdfObjectDelete(reinterpret_cast<WDFOBJECT>(m_swapChain));
        }
        m_swapChain = nullptr;
    }

    Exit RunCore()
    {
        ComPtr<IDXGIDevice> dxgiDevice;
        if (FAILED(m_device.As(&dxgiDevice))) return Exit::SwapChainLost;
        IDARG_IN_SWAPCHAINSETDEVICE setDevice = {};
        setDevice.pDevice = dxgiDevice.Get();
        if (FAILED(IddCxSwapChainSetDevice(m_swapChain, &setDevice))) return Exit::SwapChainLost;

        for (;;)
        {
            IDARG_OUT_RELEASEANDACQUIREBUFFER buffer = {};
            HRESULT hr = IddCxSwapChainReleaseAndAcquireBuffer(m_swapChain, &buffer);
            if (hr == E_PENDING)
            {
                HANDLE waits[] = { m_newFrameEvent, m_terminate };
                DWORD w = WaitForMultipleObjects(ARRAYSIZE(waits), waits, FALSE, 16);
                if (w == WAIT_OBJECT_0 + 1) return Exit::Terminate;
                if (w == WAIT_FAILED) return Exit::SwapChainLost;
                continue;
            }
            if (FAILED(hr)) return Exit::SwapChainLost;     // DXGI_ERROR_ACCESS_LOST incluido
            if (FAILED(IddCxSwapChainFinishedProcessingFrame(m_swapChain))) return Exit::SwapChainLost;
            if (WaitForSingleObject(m_terminate, 0) == WAIT_OBJECT_0) return Exit::Terminate;
        }
    }

    IDDCX_SWAPCHAIN m_swapChain;
    ComPtr<ID3D11Device> m_device;
    HANDLE m_newFrameEvent = nullptr;
    HANDLE m_thread = nullptr;
    HANDLE m_terminate = nullptr;
};

// ------------------------------------------------------------------ limpieza
EVT_WDF_OBJECT_CONTEXT_CLEANUP EvtMonitorCleanup;
EVT_WDF_OBJECT_CONTEXT_CLEANUP EvtDeviceCleanup;

void EvtMonitorCleanup(WDFOBJECT object)
{
    auto* mc = WdfObjectGet_MonitorContext(object);
    delete mc->Processor;
    mc->Processor = nullptr;
}

static void StopWatchdog();

// Al retirar el dispositivo: parar el perro guardián antes de que se descargue la DLL.
void EvtDeviceCleanup(WDFOBJECT)
{
    StopWatchdog();
    AcquireSRWLockExclusive(&g_opLock);
    g_monitor = nullptr;
    g_adapter = nullptr;
    ReleaseSRWLockExclusive(&g_opLock);
}

// ------------------------------------------------------------------ pantalla
// Quita la pantalla. Con g_opLock exclusivo.
static void DepartLocked(const wchar_t* why)
{
    if (!g_monitor) return;
    IDDCX_MONITOR monitor = g_monitor;
    g_monitor = nullptr;
    g_watchdogMs = 0;
    NTSTATUS st = IddCxMonitorDeparture(monitor);
    Log(L"ConsoleDisplay: pantalla quitada (%ls) 0x%08X\n", why, st);
}

// Crea la pantalla con g_mode. Con g_opLock exclusivo y sin g_modeLock.
static NTSTATUS ArriveLocked(OSMS_CD_ADD_OUT* out)
{
    if (!g_adapter) return STATUS_DEVICE_NOT_READY;

    // Sin EDID (descripción vacía): IddCx pide los modos por EvtMonitorGetDefaultModes.
    IDDCX_MONITOR_INFO info = {};
    info.Size = sizeof(info);
    info.MonitorType = DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INDIRECT_WIRED;
    info.ConnectorIndex = 0;
    info.MonitorDescription.Size = sizeof(info.MonitorDescription);
    info.MonitorDescription.Type = IDDCX_MONITOR_DESCRIPTION_TYPE_EDID;
    info.MonitorDescription.DataSize = 0;
    info.MonitorDescription.pData = nullptr;
    // Container id fijo: para Windows es siempre el mismo monitor (recuerda su escala y posición).
    info.MonitorContainerId = { 0x2b7d4c91, 0x5e3a, 0x4d68, { 0xa1, 0x0f, 0x83, 0x6c, 0x2e, 0x94, 0x7b, 0x15 } };

    WDF_OBJECT_ATTRIBUTES attr;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attr, MonitorContext);
    attr.EvtCleanupCallback = EvtMonitorCleanup;

    IDARG_IN_MONITORCREATE mcIn = {};
    mcIn.ObjectAttributes = &attr;
    mcIn.pMonitorInfo = &info;
    IDARG_OUT_MONITORCREATE mcOut = {};
    NTSTATUS st = IddCxMonitorCreate(g_adapter, &mcIn, &mcOut);
    if (!NT_SUCCESS(st)) { Log(L"ConsoleDisplay: IddCxMonitorCreate 0x%08X\n", st); return st; }
    WdfObjectGet_MonitorContext(mcOut.MonitorObject)->Monitor = mcOut.MonitorObject;

    IDARG_OUT_MONITORARRIVAL arrival = {};
    st = IddCxMonitorArrival(mcOut.MonitorObject, &arrival);
    if (!NT_SUCCESS(st))
    {
        Log(L"ConsoleDisplay: IddCxMonitorArrival 0x%08X\n", st);
        WdfObjectDelete(mcOut.MonitorObject);
        return st;
    }
    g_monitor = mcOut.MonitorObject;
    out->Version = OSMS_CD_VERSION;
    out->TargetId = arrival.OsTargetId;
    out->AdapterLuidLow = arrival.OsAdapterLuid.LowPart;
    out->AdapterLuidHigh = arrival.OsAdapterLuid.HighPart;
    return STATUS_SUCCESS;
}

static DWORD WINAPI WatchdogThread(LPVOID)
{
    while (WaitForSingleObject(g_watchdogStop, 250) == WAIT_TIMEOUT)
    {
        AcquireSRWLockExclusive(&g_opLock);
        if (g_monitor && g_watchdogMs && GetTickCount64() - g_lastPing > g_watchdogMs)
            DepartLocked(L"sin señales de OpenStreamMS");
        ReleaseSRWLockExclusive(&g_opLock);
    }
    return 0;
}

static void StartWatchdog()
{
    if (g_watchdogThread) return;
    g_watchdogStop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (g_watchdogStop) g_watchdogThread = CreateThread(nullptr, 0, WatchdogThread, nullptr, 0, nullptr);
}

static void StopWatchdog()
{
    if (g_watchdogStop) SetEvent(g_watchdogStop);
    if (g_watchdogThread) { WaitForSingleObject(g_watchdogThread, INFINITE); CloseHandle(g_watchdogThread); }
    if (g_watchdogStop) CloseHandle(g_watchdogStop);
    g_watchdogThread = g_watchdogStop = nullptr;
}

// ============================================================ IddCx
NTSTATUS EvtAdapterInitFinished(IDDCX_ADAPTER adapter, const IDARG_IN_ADAPTER_INIT_FINISHED* args)
{
    Log(L"ConsoleDisplay: AdapterInitFinished 0x%08X\n", args->AdapterInitStatus);
    if (!NT_SUCCESS(args->AdapterInitStatus)) return args->AdapterInitStatus;
    // La pantalla no se crea aquí: la pide OpenStreamMS con IOCTL_OSMS_CD_ADD.
    AcquireSRWLockExclusive(&g_opLock);
    g_adapter = adapter;
    ReleaseSRWLockExclusive(&g_opLock);
    return STATUS_SUCCESS;
}

NTSTATUS EvtAdapterCommitModes(IDDCX_ADAPTER, const IDARG_IN_COMMITMODES*)
{
    return STATUS_SUCCESS;
}

// Un único modo, el pedido: así Windows no puede quedarse con otro que recordara de antes.
NTSTATUS EvtParseMonitorDescription(const IDARG_IN_PARSEMONITORDESCRIPTION* in,
                                    IDARG_OUT_PARSEMONITORDESCRIPTION* out)
{
    out->MonitorModeBufferOutputCount = 1;
    out->PreferredMonitorModeIdx = 0;
    if (in->MonitorModeBufferInputCount < 1) return STATUS_SUCCESS;
    in->pMonitorModes[0] = {};
    in->pMonitorModes[0].Size = sizeof(IDDCX_MONITOR_MODE);
    in->pMonitorModes[0].Origin = IDDCX_MONITOR_MODE_ORIGIN_MONITORDESCRIPTOR;
    FillSignalInfo(in->pMonitorModes[0].MonitorVideoSignalInfo, CurrentMode(), true);
    return STATUS_SUCCESS;
}

NTSTATUS EvtMonitorGetDefaultModes(IDDCX_MONITOR, const IDARG_IN_GETDEFAULTDESCRIPTIONMODES* in,
                                   IDARG_OUT_GETDEFAULTDESCRIPTIONMODES* out)
{
    out->DefaultMonitorModeBufferOutputCount = 1;
    out->PreferredMonitorModeIdx = 0;
    if (in->DefaultMonitorModeBufferInputCount < 1) return STATUS_SUCCESS;
    in->pDefaultMonitorModes[0] = {};
    in->pDefaultMonitorModes[0].Size = sizeof(IDDCX_MONITOR_MODE);
    in->pDefaultMonitorModes[0].Origin = IDDCX_MONITOR_MODE_ORIGIN_DRIVER;
    FillSignalInfo(in->pDefaultMonitorModes[0].MonitorVideoSignalInfo, CurrentMode(), true);
    return STATUS_SUCCESS;
}

NTSTATUS EvtMonitorQueryTargetModes(IDDCX_MONITOR, const IDARG_IN_QUERYTARGETMODES* in,
                                    IDARG_OUT_QUERYTARGETMODES* out)
{
    out->TargetModeBufferOutputCount = 1;
    if (in->TargetModeBufferInputCount < 1) return STATUS_SUCCESS;
    in->pTargetModes[0] = {};
    in->pTargetModes[0].Size = sizeof(IDDCX_TARGET_MODE);
    FillSignalInfo(in->pTargetModes[0].TargetVideoSignalInfo.targetVideoSignalInfo, CurrentMode(), false);
    return STATUS_SUCCESS;
}

NTSTATUS EvtMonitorAssignSwapChain(IDDCX_MONITOR monitor, const IDARG_IN_SETSWAPCHAIN* in)
{
    auto* mc = WdfObjectGet_MonitorContext(monitor);
    ComPtr<IDXGIFactory5> factory;
    HRESULT hr = CreateDXGIFactory2(0, IID_PPV_ARGS(&factory));
    ComPtr<IDXGIAdapter1> adapter;
    if (SUCCEEDED(hr)) hr = factory->EnumAdapterByLuid(in->RenderAdapterLuid, IID_PPV_ARGS(&adapter));
    ComPtr<ID3D11Device> d3d;
    if (SUCCEEDED(hr))
        hr = D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr,
                               D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION,
                               &d3d, nullptr, nullptr);
    if (FAILED(hr))
    {
        Log(L"ConsoleDisplay: no se pudo usar el adaptador de render %08X:%08X (0x%08X)\n",
            in->RenderAdapterLuid.HighPart, in->RenderAdapterLuid.LowPart, hr);
        return STATUS_UNSUCCESSFUL;
    }
    delete mc->Processor;
    mc->Processor = new (std::nothrow) SwapChainProcessor(in->hSwapChain, d3d, in->hNextSurfaceAvailable);
    Log(L"ConsoleDisplay: swapchain asignado (adaptador %08X:%08X)\n",
        in->RenderAdapterLuid.HighPart, in->RenderAdapterLuid.LowPart);
    return mc->Processor ? STATUS_SUCCESS : STATUS_NO_MEMORY;
}

NTSTATUS EvtMonitorUnassignSwapChain(IDDCX_MONITOR monitor)
{
    auto* mc = WdfObjectGet_MonitorContext(monitor);
    delete mc->Processor;
    mc->Processor = nullptr;
    return STATUS_SUCCESS;
}

// ============================================================ IOCTL
static NTSTATUS HandleAdd(WDFREQUEST request, size_t inputLength, size_t outputLength, size_t* written)
{
    OSMS_CD_ADD_IN* in = nullptr;
    OSMS_CD_ADD_OUT* out = nullptr;
    if (inputLength < sizeof(OSMS_CD_ADD_IN) || outputLength < sizeof(OSMS_CD_ADD_OUT) ||
        !NT_SUCCESS(WdfRequestRetrieveInputBuffer(request, sizeof(*in), reinterpret_cast<PVOID*>(&in), nullptr)) ||
        !NT_SUCCESS(WdfRequestRetrieveOutputBuffer(request, sizeof(*out), reinterpret_cast<PVOID*>(&out), nullptr)))
        return STATUS_BUFFER_TOO_SMALL;

    // Con METHOD_BUFFERED la entrada y la salida comparten búfer: se copia antes de escribir.
    const OSMS_CD_ADD_IN req = *in;
    if (req.Version != OSMS_CD_VERSION ||
        req.Width < OSMS_CD_MIN_SIDE || req.Width > OSMS_CD_MAX_SIDE ||
        req.Height < OSMS_CD_MIN_SIDE || req.Height > OSMS_CD_MAX_SIDE ||
        req.RefreshHz < OSMS_CD_MIN_HZ || req.RefreshHz > OSMS_CD_MAX_HZ ||
        req.WatchdogMs > OSMS_CD_MAX_WATCHDOG_MS)
    {
        Log(L"ConsoleDisplay: ADD rechazado (v%u %ux%u@%u, perro %u ms)\n",
            req.Version, req.Width, req.Height, req.RefreshHz, req.WatchdogMs);
        return STATUS_INVALID_PARAMETER;
    }

    AcquireSRWLockExclusive(&g_opLock);
    DepartLocked(L"sustituida por otra");
    ModeDef mode = { req.Width, req.Height, ClampHz(req.RefreshHz, req.Height) };
    AcquireSRWLockExclusive(&g_modeLock);
    g_mode = mode;
    ReleaseSRWLockExclusive(&g_modeLock);

    OSMS_CD_ADD_OUT result = {};
    NTSTATUS st = ArriveLocked(&result);
    if (NT_SUCCESS(st))
    {
        g_lastPing = GetTickCount64();
        g_watchdogMs = req.WatchdogMs;
        *out = result;
        *written = sizeof(result);
        Log(L"ConsoleDisplay: pantalla %ux%u@%u creada (adaptador %08X:%08X, target %u, perro %u ms)\n",
            mode.Width, mode.Height, mode.VSync, result.AdapterLuidHigh, result.AdapterLuidLow,
            result.TargetId, req.WatchdogMs);
    }
    if (NT_SUCCESS(st)) StartWatchdog();     // con g_opLock: dos ADD a la vez no crean dos hilos
    ReleaseSRWLockExclusive(&g_opLock);
    return st;
}

void EvtDeviceIoControl(WDFDEVICE, WDFREQUEST request, size_t outputLength, size_t inputLength, ULONG code)
{
    NTSTATUS st = STATUS_INVALID_DEVICE_REQUEST;
    size_t written = 0;
    switch (code)
    {
    case IOCTL_OSMS_CD_ADD:
        st = HandleAdd(request, inputLength, outputLength, &written);
        break;
    case IOCTL_OSMS_CD_PING:
        AcquireSRWLockExclusive(&g_opLock);
        g_lastPing = GetTickCount64();
        st = g_monitor ? STATUS_SUCCESS : STATUS_NOT_FOUND;   // sin pantalla: OpenStreamMS lo sabe
        ReleaseSRWLockExclusive(&g_opLock);
        break;
    case IOCTL_OSMS_CD_REMOVE:
        AcquireSRWLockExclusive(&g_opLock);
        DepartLocked(L"la pide quitar OpenStreamMS");
        ReleaseSRWLockExclusive(&g_opLock);
        st = STATUS_SUCCESS;
        break;
    default:
        Log(L"ConsoleDisplay: IOCTL 0x%08X desconocido, rechazado\n", code);
        break;
    }
    WdfRequestCompleteWithInformation(request, st, written);
}

// ============================================================ WDF
NTSTATUS EvtDeviceD0Entry(WDFDEVICE device, WDF_POWER_DEVICE_STATE)
{
    auto* dc = WdfObjectGet_DeviceContext(device);
    if (dc->Adapter) return STATUS_SUCCESS;     // ya creado en un D0Entry anterior

    IDDCX_ENDPOINT_VERSION version = {};
    version.Size = sizeof(version);
    version.MajorVer = 0;
    version.MinorVer = 1;

    IDDCX_ADAPTER_CAPS caps = {};
    caps.Size = sizeof(caps);
    caps.Flags = IDDCX_ADAPTER_FLAGS_NONE;     // driver de consola
    caps.MaxMonitorsSupported = 1;
    caps.EndPointDiagnostics.Size = sizeof(caps.EndPointDiagnostics);
    caps.EndPointDiagnostics.GammaSupport = IDDCX_FEATURE_IMPLEMENTATION_NONE;
    caps.EndPointDiagnostics.TransmissionType = IDDCX_TRANSMISSION_TYPE_OTHER;
    caps.EndPointDiagnostics.pEndPointFriendlyName = L"OpenStreamMS Console Display";
    caps.EndPointDiagnostics.pEndPointModelName = L"OsmsConsoleDisplay";
    caps.EndPointDiagnostics.pEndPointManufacturerName = L"OpenStreamMS";
    caps.EndPointDiagnostics.pHardwareVersion = &version;
    caps.EndPointDiagnostics.pFirmwareVersion = &version;

    WDF_OBJECT_ATTRIBUTES adAttr;
    WDF_OBJECT_ATTRIBUTES_INIT(&adAttr);
    IDARG_IN_ADAPTER_INIT initIn = {};
    initIn.WdfDevice = device;
    initIn.pCaps = &caps;
    initIn.ObjectAttributes = &adAttr;
    IDARG_OUT_ADAPTER_INIT initOut = {};
    NTSTATUS st = IddCxAdapterInitAsync(&initIn, &initOut);
    Log(L"ConsoleDisplay: IddCxAdapterInitAsync 0x%08X\n", st);
    if (NT_SUCCESS(st)) dc->Adapter = initOut.AdapterObject;
    return st;
}

NTSTATUS EvtDeviceAdd(WDFDRIVER, PWDFDEVICE_INIT deviceInit)
{
    IDD_CX_CLIENT_CONFIG cfg;
    IDD_CX_CLIENT_CONFIG_INIT(&cfg);
    cfg.EvtIddCxAdapterInitFinished               = EvtAdapterInitFinished;
    cfg.EvtIddCxAdapterCommitModes                = EvtAdapterCommitModes;
    cfg.EvtIddCxParseMonitorDescription           = EvtParseMonitorDescription;
    cfg.EvtIddCxMonitorGetDefaultDescriptionModes = EvtMonitorGetDefaultModes;
    cfg.EvtIddCxMonitorQueryTargetModes           = EvtMonitorQueryTargetModes;
    cfg.EvtIddCxMonitorAssignSwapChain            = EvtMonitorAssignSwapChain;
    cfg.EvtIddCxMonitorUnassignSwapChain          = EvtMonitorUnassignSwapChain;
    cfg.EvtIddCxDeviceIoControl                   = EvtDeviceIoControl;
    NTSTATUS st = IddCxDeviceInitConfig(deviceInit, &cfg);
    if (!NT_SUCCESS(st)) { Log(L"ConsoleDisplay: IddCxDeviceInitConfig 0x%08X\n", st); return st; }

    WDF_PNPPOWER_EVENT_CALLBACKS pnp;
    WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&pnp);
    pnp.EvtDeviceD0Entry = EvtDeviceD0Entry;
    WdfDeviceInitSetPnpPowerEventCallbacks(deviceInit, &pnp);

    WDF_OBJECT_ATTRIBUTES devAttr;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&devAttr, DeviceContext);
    devAttr.EvtCleanupCallback = EvtDeviceCleanup;

    WDFDEVICE device = nullptr;
    st = WdfDeviceCreate(&deviceInit, &devAttr, &device);
    if (!NT_SUCCESS(st)) { Log(L"ConsoleDisplay: WdfDeviceCreate 0x%08X\n", st); return st; }

    st = WdfDeviceCreateDeviceInterface(device, &OSMS_CONSOLE_DISPLAY_INTERFACE_GUID, nullptr);
    if (!NT_SUCCESS(st)) { Log(L"ConsoleDisplay: WdfDeviceCreateDeviceInterface 0x%08X\n", st); return st; }

    st = IddCxDeviceInitialize(device);
    Log(L"ConsoleDisplay: EvtDeviceAdd (IddCxDeviceInitialize) 0x%08X\n", st);
    return st;
}

} // namespace osms::cdisp

extern "C" DRIVER_INITIALIZE DriverEntry;

extern "C" NTSTATUS DriverEntry(PDRIVER_OBJECT driverObject, PUNICODE_STRING registryPath)
{
    WDF_DRIVER_CONFIG config;
    WDF_DRIVER_CONFIG_INIT(&config, osms::cdisp::EvtDeviceAdd);
    WDF_OBJECT_ATTRIBUTES attr;
    WDF_OBJECT_ATTRIBUTES_INIT(&attr);
    return WdfDriverCreate(driverObject, registryPath, &attr, &config, WDF_NO_HANDLE);
}
