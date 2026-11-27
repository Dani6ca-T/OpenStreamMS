// FramePublisher.cpp — ver FramePublisher.h.

#include "FramePublisher.h"
#include <dxgi1_2.h>
#include <sddl.h>
#include <atomic>
#include <cstdio>
#include <utility>

using namespace Microsoft::WRL;
namespace osms::ridd {

// TextureGeneration única en todo el proceso, no por publicador. Al perder el swapchain
// (p. ej. el escritorio seguro del UAC) IddCx asigna otro y el driver crea otro
// FramePublisher en el mismo WUDFHost: con un contador por publicador volvía a 1, el
// consumidor veía la misma generación y el mismo pid y seguía leyendo la textura vieja, en
// la que ya nadie escribía (pantalla negra).
static std::atomic<uint32_t> g_textureGeneration{ 0 };

static void Log(const wchar_t* fmt, ...)
{
    wchar_t buf[256];
    va_list args;
    va_start(args, fmt);
    _vsnwprintf_s(buf, _TRUNCATE, fmt, args);
    va_end(args);
    OutputDebugStringW(buf);
}

FramePublisher::FramePublisher(ComPtr<ID3D11Device> device, ComPtr<ID3D11DeviceContext> context,
                               UINT32 sessionId, const wchar_t* ns, const wchar_t* sddl)
    : m_device(std::move(device)), m_context(std::move(context)),
      m_sessionId(sessionId), m_sddl(sddl)
{
    wcsncpy_s(m_ns, ns, _TRUNCATE);
}

FramePublisher::~FramePublisher()
{
    m_sharedMutex.Reset();
    m_shared.Reset();
    if (m_sharedHandle) CloseHandle(m_sharedHandle);
    CloseSharedObjects();
}

void FramePublisher::CloseSharedObjects()
{
    if (m_slot) { UnmapViewOfFile(m_slot); m_slot = nullptr; }
    if (m_slotMap) { CloseHandle(m_slotMap); m_slotMap = nullptr; }
    if (m_evReady) { CloseHandle(m_evReady); m_evReady = nullptr; }
    if (m_evDone) { CloseHandle(m_evDone); m_evDone = nullptr; }
}

void FramePublisher::SetSession(UINT32 sessionId)
{
    if (sessionId == m_sessionId) return;
    CloseSharedObjects();
    m_sessionId = sessionId;
}

bool FramePublisher::EnsureSharedObjects()
{
    if (m_slot && m_evReady && m_evDone) return true;

    PSECURITY_DESCRIPTOR sd = nullptr;
    if (m_sddl && !ConvertStringSecurityDescriptorToSecurityDescriptorW(m_sddl, SDDL_REVISION_1, &sd, nullptr))
        return false;
    SECURITY_ATTRIBUTES sa = { sizeof(sa), sd, FALSE };
    SECURITY_ATTRIBUTES* psa = sd ? &sa : nullptr;

    wchar_t name[128];
    if (!m_slotMap)
    {
        swprintf_s(name, REMOTEIDD_FMT_SLOT, m_ns, m_sessionId);
        m_slotMap = CreateFileMappingW(INVALID_HANDLE_VALUE, psa, PAGE_READWRITE, 0,
                                       sizeof(RemoteIddSharedSlot), name);
    }
    if (m_slotMap && !m_slot)
        m_slot = reinterpret_cast<RemoteIddSharedSlot*>(
            MapViewOfFile(m_slotMap, FILE_MAP_WRITE, 0, 0, sizeof(RemoteIddSharedSlot)));
    if (!m_evReady)
    {
        swprintf_s(name, REMOTEIDD_FMT_READY, m_ns, m_sessionId);
        m_evReady = CreateEventW(psa, FALSE, FALSE, name);
    }
    if (!m_evDone)
    {
        swprintf_s(name, REMOTEIDD_FMT_DONE, m_ns, m_sessionId);
        m_evDone = CreateEventW(psa, FALSE, FALSE, name);
    }
    if (sd) LocalFree(sd);

    if (!m_slot || !m_evReady || !m_evDone)
    {
        Log(L"RemoteIdd: no se pudieron crear los objetos de SharedFrame (err %lu)\n", GetLastError());
        return false;   // se reintenta en el siguiente frame; lo ya creado se reutiliza
    }
    m_slot->Version = REMOTEIDD_SHARED_VERSION;
    m_slot->SessionId = m_sessionId;
    m_info.ProducerPid = GetCurrentProcessId();
    return true;
}

bool FramePublisher::EnsureSharedTexture(const D3D11_TEXTURE2D_DESC& src)
{
    if (m_shared)
    {
        D3D11_TEXTURE2D_DESC cur;
        m_shared->GetDesc(&cur);
        if (cur.Width == src.Width && cur.Height == src.Height && cur.Format == src.Format)
            return true;
    }

    // Cambio de tamaño/formato (o primer frame): se recrea y sube TextureGeneration. Un frame
    // guardado del tamaño anterior ya no sirve.
    m_hasPending = false;
    m_sharedMutex.Reset();
    m_shared.Reset();
    if (m_sharedHandle) { CloseHandle(m_sharedHandle); m_sharedHandle = nullptr; }

    D3D11_TEXTURE2D_DESC desc = {};
    desc.Width = src.Width;
    desc.Height = src.Height;
    desc.MipLevels = 1;
    desc.ArraySize = 1;
    desc.Format = src.Format;
    desc.SampleDesc.Count = 1;
    desc.Usage = D3D11_USAGE_DEFAULT;
    desc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
    desc.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;

    ComPtr<ID3D11Texture2D> tex;
    ComPtr<IDXGIKeyedMutex> mutex;
    ComPtr<IDXGIResource1> res;
    HANDLE h = nullptr;
    if (FAILED(m_device->CreateTexture2D(&desc, nullptr, &tex)) ||
        FAILED(tex.As(&mutex)) || FAILED(tex.As(&res)) ||
        FAILED(res->CreateSharedHandle(nullptr, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE,
                                       nullptr, &h)))
    {
        Log(L"RemoteIdd: no se pudo crear la textura compartida %ux%u fmt %u\n",
            src.Width, src.Height, static_cast<unsigned>(src.Format));
        return false;
    }

    m_shared = tex;
    m_sharedMutex = mutex;
    m_sharedHandle = h;
    m_textureChanged = true;
    m_info.TextureGeneration = ++g_textureGeneration;
    return true;
}

bool FramePublisher::EnsurePendingTexture(const D3D11_TEXTURE2D_DESC& src)
{
    if (m_pending)
    {
        D3D11_TEXTURE2D_DESC cur;
        m_pending->GetDesc(&cur);
        if (cur.Width == src.Width && cur.Height == src.Height && cur.Format == src.Format)
            return true;
        m_pending.Reset();
    }

    D3D11_TEXTURE2D_DESC desc = {};
    desc.Width = src.Width;
    desc.Height = src.Height;
    desc.MipLevels = 1;
    desc.ArraySize = 1;
    desc.Format = src.Format;
    desc.SampleDesc.Count = 1;
    desc.Usage = D3D11_USAGE_DEFAULT;
    if (FAILED(m_device->CreateTexture2D(&desc, nullptr, &m_pending)))
    {
        Log(L"RemoteIdd: no se pudo crear la textura de espera %ux%u fmt %u\n",
            src.Width, src.Height, static_cast<unsigned>(src.Format));
        return false;
    }
    return true;
}

static bool MutexTaken(HRESULT hr)
{
    return hr == S_OK || hr == static_cast<HRESULT>(WAIT_ABANDONED);
}

static LONGLONG QpcNow()
{
    LARGE_INTEGER t;
    QueryPerformanceCounter(&t);
    return t.QuadPart;
}

static LONGLONG QpcFreq()
{
    static const LONGLONG f = [] { LARGE_INTEGER x; QueryPerformanceFrequency(&x); return x.QuadPart; }();
    return f;
}

bool FramePublisher::AcquireBriefly()
{
    // Sunshine coge la textura justo después de FrameReady y la suelta en cuanto encola su copia
    // (decenas o cientos de µs). Si llega un frame en ese rato, esperar a que la suelte cuesta
    // menos que apartarlo: apartado, o lo sustituye el siguiente (el stream se salta uno) o sale
    // tarde. Sondeo y no AcquireSync con timeout: los timeouts del kernel van a ~15,6 ms.
    LONGLONG start = QpcNow();
    if (start < m_noWaitUntil) return false;
    const LONGLONG deadline = start + static_cast<LONGLONG>(kBusyWaitMs * static_cast<double>(QpcFreq()) / 1000.0);
    for (;;)
    {
        for (int i = 0; i < 64; ++i) YieldProcessor();
        LONGLONG now = QpcNow();
        if (MutexTaken(m_sharedMutex->AcquireSync(0, 0)))
        {
            double waited = static_cast<double>(now - start) * 1000.0 / static_cast<double>(QpcFreq());
            if (waited > m_stats.MaxWaitMs) m_stats.MaxWaitMs = waited;
            return true;
        }
        if (now >= deadline)
        {
            m_noWaitUntil = now + static_cast<LONGLONG>(kBusyBackoffMs * static_cast<double>(QpcFreq()) / 1000.0);
            return false;
        }
    }
}

void FramePublisher::CopyAndPublish(ID3D11Texture2D* src, UINT64 qpcPresent)
{
    m_context->CopyResource(m_shared.Get(), src);
    m_sharedMutex->ReleaseSync(0);

    D3D11_TEXTURE2D_DESC desc;
    m_shared->GetDesc(&desc);
    m_info.Width = desc.Width;
    m_info.Height = desc.Height;
    m_info.DxgiFormat = static_cast<uint32_t>(desc.Format);
    m_info.SharedTextureHandle = reinterpret_cast<uint64_t>(m_sharedHandle);
    m_info.FrameId++;
    m_info.QpcPresent = qpcPresent;
    m_info.Flags = m_textureChanged ? REMOTEIDD_FLAG_TEXTURE_CHANGED : 0;
    m_textureChanged = false;

    RemoteIddSlotPublish(m_slot, m_info);
    SetEvent(m_evReady);
}

FramePublisher::Result FramePublisher::Publish(ID3D11Texture2D* src, UINT64 qpcPresent)
{
    if (!src || !EnsureSharedObjects()) return Result::Failed;

    D3D11_TEXTURE2D_DESC desc;
    src->GetDesc(&desc);
    if (!EnsureSharedTexture(desc)) return Result::Failed;

    // Llega uno más nuevo: el guardado ya no hace falta.
    if (m_hasPending)
    {
        m_hasPending = false;
        ++m_stats.Superseded;
    }

    // Limitador por llegada también en la GPU: AcquireSync con timeout 0 nunca bloquea, y si el
    // consumidor tiene la textura se le espera como mucho kBusyWaitMs.
    bool taken = MutexTaken(m_sharedMutex->AcquireSync(0, 0));
    bool waited = !taken && AcquireBriefly();
    if (taken || waited)
    {
        CopyAndPublish(src, qpcPresent);
        ++m_stats.Published;
        if (waited) ++m_stats.Waited;
        return Result::Published;
    }

    // El consumidor sigue con la textura. Antes este frame se perdía, y si era el último (la
    // pantalla se queda quieta) el cliente seguía viendo el anterior hasta el siguiente cambio.
    // Se guarda una copia (en la GPU) y FlushPending la publica en cuanto la suelte. Flush: la
    // lectura de `src` tiene que salir antes de devolver el buffer a IddCx.
    if (!EnsurePendingTexture(desc)) return Result::Failed;
    m_context->CopyResource(m_pending.Get(), src);
    m_context->Flush();
    m_hasPending = true;
    m_pendingQpcPresent = qpcPresent;
    QueryPerformanceCounter(&m_pendingSince);
    ++m_stats.Deferred;
    return Result::Deferred;
}

double FramePublisher::PendingAgeMs() const
{
    if (!m_hasPending) return 0;
    LARGE_INTEGER now, freq;
    QueryPerformanceCounter(&now);
    QueryPerformanceFrequency(&freq);
    return static_cast<double>(now.QuadPart - m_pendingSince.QuadPart) * 1000.0 / static_cast<double>(freq.QuadPart);
}

FramePublisher::Result FramePublisher::FlushPending(double minAgeMs)
{
    if (!m_hasPending || !m_sharedMutex || !m_slot) return Result::Failed;
    double age = PendingAgeMs();
    if (age < minAgeMs) return Result::Deferred;
    if (!MutexTaken(m_sharedMutex->AcquireSync(0, 0))) return Result::Deferred;

    CopyAndPublish(m_pending.Get(), m_pendingQpcPresent);
    m_hasPending = false;
    ++m_stats.Recovered;
    if (age > m_stats.MaxDeferMs) m_stats.MaxDeferMs = age;
    return Result::Published;
}

} // namespace osms::ridd
