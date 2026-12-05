// Driver.h — RemoteIdd, driver IddCx de sesión remota (spike, no funcional solo).
//
// Se compila con las cabeceras de IddCx 1.10 pero exige solo IddCx 1.4 (primera versión con
// IDD remotos) y UMDF 2.31: carga en Windows 10. Lo de 1.10 (HDR) se usa solo si existe.
#pragma once

#include <windows.h>
#include <bugcodes.h>
#include <wudfwdm.h>
#include <wdf.h>
#include <iddcx.h>

#include <dxgi1_5.h>
#include <d3d11_2.h>
#include <avrt.h>
#include <wrl.h>

#include "FramePublisher.h"
#include "RemoteIddIoctl.h"

namespace osms::ridd
{
    class SwapChainProcessor;

    // Contexto del dispositivo WDF. El adaptador se crea una sola vez (primer D0Entry).
    struct DeviceContext
    {
        IDDCX_ADAPTER  Adapter = nullptr;
    };
    WDF_DECLARE_CONTEXT_TYPE(DeviceContext);

    // Contexto del adaptador IddCx.
    struct AdapterContext
    {
        IDDCX_ADAPTER  Adapter = nullptr;
    };
    WDF_DECLARE_CONTEXT_TYPE(AdapterContext);

    // Contexto del monitor IddCx. WDF lo da a cero; Processor se libera en Unassign y,
    // si el monitor desaparece antes, en EvtMonitorCleanup.
    struct MonitorContext
    {
        IDDCX_MONITOR       Monitor = nullptr;
        AdapterContext*     Owner = nullptr;
        SwapChainProcessor* Processor = nullptr;
    };
    WDF_DECLARE_CONTEXT_TYPE(MonitorContext);

    // Hilo que consume el swapchain asignado a un monitor y publica cada frame por
    // el contrato de SharedFrame.h. Un hilo AVRT ("Distribution") por swapchain.
    class SwapChainProcessor
    {
    public:
        SwapChainProcessor(IDDCX_SWAPCHAIN swapChain,
                           Microsoft::WRL::ComPtr<ID3D11Device> device,
                           Microsoft::WRL::ComPtr<ID3D11DeviceContext> context,
                           HANDLE newFrameEvent);
        ~SwapChainProcessor();

        SwapChainProcessor(const SwapChainProcessor&) = delete;
        SwapChainProcessor& operator=(const SwapChainProcessor&) = delete;

    private:
        enum class Exit { Terminate, SwapChainLost };

        static DWORD CALLBACK ThreadProc(LPVOID ctx);
        void Run();
        Exit RunCore();
        void PublishSurface(IDXGIResource* surface, UINT64 presentQpc);
        // HDR: formato y espacio de color de los frames, para registrar solo cuando cambian.
        void NoteSurface(IDXGIResource* surface, UINT colorSpace, UINT sdrWhiteLevel);
        UINT m_lastFormat = 0;
        UINT m_lastColorSpace = ~0u;
        // HDR (IddCx 1.10): estadísticas de cada frame, obligatorias para el swapchain.
        void ReportFrame(UINT frameNumber, UINT64 acquireQpc, UINT64 sendStart, UINT64 sendStop);
        bool m_reportFailed = false;
        UINT m_framePixels = 0;
        UINT m_frameBytes = 0;
        void LogStatsIfDue();

        IDDCX_SWAPCHAIN m_swapChain;
        Microsoft::WRL::ComPtr<ID3D11Device> m_device;
        HANDLE m_newFrameEvent = nullptr;   // lo señala IddCx cuando hay buffer nuevo
        HANDLE m_thread = nullptr;
        HANDLE m_terminate = nullptr;       // manual-reset, para parar el hilo
        HANDLE m_graceTimer = nullptr;      // espera mínima de un frame guardado (RunCore)

        // Copia cada frame a la textura compartida y lo publica (SharedFrame.h).
        FramePublisher m_publisher;

        // Ventana de 5 s de los contadores del publicador (ver LogStatsIfDue).
        ULONGLONG m_statsStart = 0;
        UINT m_statsWindows = 0;
    };

    // === Callbacks del framework / IddCx (implementados en Driver.cpp) ===
    EVT_WDF_DRIVER_DEVICE_ADD           EvtDeviceAdd;
    EVT_WDF_DEVICE_D0_ENTRY             EvtDeviceD0Entry;
    EVT_IDD_CX_DEVICE_IO_CONTROL        EvtDeviceIoControl;
    EVT_WDF_OBJECT_CONTEXT_CLEANUP      EvtMonitorCleanup;

    EVT_IDD_CX_ADAPTER_INIT_FINISHED            EvtAdapterInitFinished;
    EVT_IDD_CX_ADAPTER_COMMIT_MODES             EvtAdapterCommitModes;
    EVT_IDD_CX_PARSE_MONITOR_DESCRIPTION        EvtParseMonitorDescription;
    EVT_IDD_CX_MONITOR_GET_DEFAULT_DESCRIPTION_MODES EvtMonitorGetDefaultModes;
    EVT_IDD_CX_MONITOR_QUERY_TARGET_MODES       EvtMonitorQueryTargetModes;
    EVT_IDD_CX_MONITOR_ASSIGN_SWAPCHAIN         EvtMonitorAssignSwapChain;
    EVT_IDD_CX_MONITOR_UNASSIGN_SWAPCHAIN       EvtMonitorUnassignSwapChain;

    // HDR (IddCx 1.10): solo se registran si la sesión lo pide (OsmsHdr) y Windows los tiene.
    EVT_IDD_CX_ADAPTER_QUERY_TARGET_INFO        EvtAdapterQueryTargetInfo;
    EVT_IDD_CX_ADAPTER_COMMIT_MODES2            EvtAdapterCommitModes2;
    EVT_IDD_CX_PARSE_MONITOR_DESCRIPTION2       EvtParseMonitorDescription2;
    EVT_IDD_CX_MONITOR_QUERY_TARGET_MODES2      EvtMonitorQueryTargetModes2;
    EVT_IDD_CX_MONITOR_SET_GAMMA_RAMP           EvtMonitorSetGammaRamp;
    EVT_IDD_CX_MONITOR_SET_DEFAULT_HDR_METADATA EvtMonitorSetDefaultHdrMetaData;
}
