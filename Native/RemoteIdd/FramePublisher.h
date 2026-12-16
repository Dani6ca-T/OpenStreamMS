// FramePublisher.h — lado productor del contrato SharedFrame.h.
//
// Independiente de IddCx: el driver le pasa cada buffer del swapchain y el test de
// rendimiento le pasa texturas propias, así se mide exactamente el mismo código.
// Copia el frame a una textura compartida (handle NT + keyed mutex) y lo publica en el
// slot con seqlock. Nunca espera más de medio milisegundo: si el consumidor tiene la textura,
// se reintenta ese rato (Sunshine solo la retiene mientras encola su copia) y, si no la suelta,
// el frame se guarda en una textura propia y FlushPending lo publica en cuanto la suelte (si
// antes no llega otro). Así no se pierde el último frame cuando la pantalla se queda quieta.
#pragma once

#include <windows.h>
#include <d3d11_1.h>
#include <wrl/client.h>

#include "SharedFrame.h"

namespace osms::ridd
{
    class FramePublisher
    {
    public:
        // Deferred: el consumidor tenía la textura; el frame queda guardado para FlushPending.
        enum class Result { Published, Deferred, Failed };

        // Contadores desde la creación (o el último TakeStats).
        struct Stats
        {
            UINT64 Published = 0;     // publicados al llegar (incluidos los de Waited)
            UINT64 Waited = 0;        // publicados al llegar tras esperar un poco a que la soltara
            double MaxWaitMs = 0;     // la más larga de esas esperas
            UINT64 Deferred = 0;      // guardados porque el consumidor tenía la textura
            UINT64 Recovered = 0;     // guardados y publicados después por FlushPending
            UINT64 Superseded = 0;    // guardados y sustituidos por uno más nuevo antes de publicarse
            double MaxDeferMs = 0;    // espera más larga de un frame guardado hasta publicarse
        };

        // ns: REMOTEIDD_NS en el driver; L"Local\\" en pruebas sin privilegios.
        // sddl: DACL de los objetos con nombre; nullptr = seguridad por defecto.
        FramePublisher(Microsoft::WRL::ComPtr<ID3D11Device> device,
                       Microsoft::WRL::ComPtr<ID3D11DeviceContext> context,
                       UINT32 sessionId,
                       const wchar_t* ns = REMOTEIDD_NS,
                       const wchar_t* sddl = REMOTEIDD_SDDL);
        ~FramePublisher();

        FramePublisher(const FramePublisher&) = delete;
        FramePublisher& operator=(const FramePublisher&) = delete;

        Result Publish(ID3D11Texture2D* src, UINT64 qpcPresent);

        // Publica el frame guardado si lleva al menos `minAgeMs` guardado y el consumidor ya
        // soltó la textura. Published si lo publicó, Deferred si aún no (se queda guardado),
        // Failed si no había ninguno. La espera mínima evita darle al consumidor un frame viejo
        // cuando está a punto de llegar otro: solo hace falta si la pantalla se queda quieta.
        Result FlushPending(double minAgeMs = 0);
        bool   HasPending() const { return m_hasPending; }
        double PendingAgeMs() const;

        // Evento que el consumidor señala al soltar la textura (FrameDone); nullptr si aún no
        // existe. Sirve para esperar a publicar el frame guardado sin sondear.
        HANDLE DoneEvent() const { return m_evDone; }

        Stats  TakeStats() { Stats s = m_stats; m_stats = {}; return s; }

        // Cambia la sesión de los objetos con nombre (la da el proveedor de protocolo
        // después de cargar el driver). Se recrean en el siguiente Publish.
        void   SetSession(UINT32 sessionId);

        // Crea ya el slot y los eventos de la sesión actual, sin esperar al primer frame (no
        // usa el dispositivo D3D). false si aún no hay sesión o no se pudieron crear.
        bool   Prepare() { return m_sessionId != 0 && EnsureSharedObjects(); }

        void   SetRefresh(UINT32 numer, UINT32 denom) { m_info.RefreshNumer = numer; m_info.RefreshDenom = denom; }
        UINT64 LastFrameId() const { return m_info.FrameId; }

    private:
        bool EnsureSharedObjects();
        void CloseSharedObjects();
        bool EnsureSharedTexture(const D3D11_TEXTURE2D_DESC& src);
        bool EnsurePendingTexture(const D3D11_TEXTURE2D_DESC& src);
        // Con el keyed mutex ya tomado: copia `src` a la textura compartida, lo suelta y publica.
        void CopyAndPublish(ID3D11Texture2D* src, UINT64 qpcPresent);
        // Reintenta tomar el keyed mutex durante kBusyWaitMs como mucho. Si no lo consigue, no
        // vuelve a esperar en kBusyBackoffMs: un consumidor que lo retiene mucho no cuesta CPU.
        bool AcquireBriefly();

        static constexpr double kBusyWaitMs = 0.5;
        static constexpr double kBusyBackoffMs = 250.0;

        Microsoft::WRL::ComPtr<ID3D11Device> m_device;
        Microsoft::WRL::ComPtr<ID3D11DeviceContext> m_context;
        UINT32 m_sessionId;
        wchar_t m_ns[16] = {};
        const wchar_t* m_sddl;

        HANDLE m_slotMap = nullptr;
        RemoteIddSharedSlot* m_slot = nullptr;
        HANDLE m_evReady = nullptr;
        HANDLE m_evDone = nullptr;

        Microsoft::WRL::ComPtr<ID3D11Texture2D> m_shared;
        Microsoft::WRL::ComPtr<IDXGIKeyedMutex> m_sharedMutex;
        HANDLE m_sharedHandle = nullptr;
        bool m_textureChanged = false;

        // Último frame que no se pudo publicar (consumidor con la textura). Privada: mismo
        // tamaño y formato que la compartida, sin handle.
        Microsoft::WRL::ComPtr<ID3D11Texture2D> m_pending;
        bool   m_hasPending = false;
        UINT64 m_pendingQpcPresent = 0;
        LARGE_INTEGER m_pendingSince = {};
        LONGLONG m_noWaitUntil = 0;   // QPC hasta el que no se espera al consumidor

        RemoteIddFrameInfo m_info = {};
        Stats m_stats;
    };
}
