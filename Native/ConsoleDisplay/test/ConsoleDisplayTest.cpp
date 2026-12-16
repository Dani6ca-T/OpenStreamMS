// ConsoleDisplayTest.cpp — prueba OsmsConsoleDisplay instalado (como administrador o SYSTEM).
//   ConsoleDisplayTest.exe add <ancho> <alto> <hz> [segundos=10]   crea la pantalla, la mantiene
//       viva con PING, comprueba que Windows la tiene activa con ese modo y la quita
//   ConsoleDisplayTest.exe watchdog <ancho> <alto> <hz>            la crea con perro de 2 s, no
//       hace PING y comprueba que el driver la quita solo
// Sale con 0 si todo va bien.
#include <windows.h>
#include <initguid.h>
#include <setupapi.h>
#include <stdio.h>
#include <stdlib.h>
#include <vector>

#include "../ConsoleDisplayIoctl.h"

static HANDLE Open()
{
    HDEVINFO set = SetupDiGetClassDevsW(&OSMS_CONSOLE_DISPLAY_INTERFACE_GUID, nullptr, nullptr,
                                        DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
    if (set == INVALID_HANDLE_VALUE) return INVALID_HANDLE_VALUE;
    HANDLE h = INVALID_HANDLE_VALUE;
    SP_DEVICE_INTERFACE_DATA d{ sizeof d };
    for (DWORD i = 0; h == INVALID_HANDLE_VALUE &&
                      SetupDiEnumDeviceInterfaces(set, nullptr, &OSMS_CONSOLE_DISPLAY_INTERFACE_GUID, i, &d); ++i)
    {
        DWORD size = 0;
        SetupDiGetDeviceInterfaceDetailW(set, &d, nullptr, 0, &size, nullptr);
        std::vector<BYTE> buf(size);
        auto* detail = reinterpret_cast<SP_DEVICE_INTERFACE_DETAIL_DATA_W*>(buf.data());
        detail->cbSize = sizeof(*detail);
        if (SetupDiGetDeviceInterfaceDetailW(set, &d, detail, size, nullptr, nullptr))
            h = CreateFileW(detail->DevicePath, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                            nullptr, OPEN_EXISTING, 0, nullptr);
    }
    SetupDiDestroyDeviceInfoList(set);
    return h;
}

// Modo activo de la ruta CCD de esa pantalla; false si no está activa.
static bool ActiveMode(const OSMS_CD_ADD_OUT& o, UINT32* w, UINT32* h, double* hz)
{
    UINT32 np = 0, nm = 0;
    if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &np, &nm) != ERROR_SUCCESS) return false;
    std::vector<DISPLAYCONFIG_PATH_INFO> paths(np);
    std::vector<DISPLAYCONFIG_MODE_INFO> modes(nm);
    if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &np, paths.data(), &nm, modes.data(), nullptr) != ERROR_SUCCESS)
        return false;
    for (UINT32 i = 0; i < np; ++i)
    {
        const auto& t = paths[i].targetInfo;
        if (t.adapterId.LowPart != o.AdapterLuidLow || t.adapterId.HighPart != o.AdapterLuidHigh || t.id != o.TargetId)
            continue;
        UINT32 src = paths[i].sourceInfo.modeInfoIdx;
        if (src == DISPLAYCONFIG_PATH_MODE_IDX_INVALID || src >= nm) return false;
        *w = modes[src].sourceMode.width;
        *h = modes[src].sourceMode.height;
        *hz = t.refreshRate.Denominator ? double(t.refreshRate.Numerator) / t.refreshRate.Denominator : 0;
        return true;
    }
    return false;
}

static bool Io(HANDLE dev, DWORD code, const void* in, DWORD inSize, void* out, DWORD outSize)
{
    DWORD ret = 0;
    return DeviceIoControl(dev, code, const_cast<void*>(in), inSize, out, outSize, &ret, nullptr) != FALSE;
}

// Espera hasta que la pantalla esté (o no) activa, como mucho timeoutMs.
static bool WaitActive(const OSMS_CD_ADD_OUT& o, bool want, DWORD timeoutMs, UINT32* w, UINT32* h, double* hz)
{
    for (DWORD waited = 0;; waited += 100)
    {
        bool active = ActiveMode(o, w, h, hz);
        if (active == want) return true;
        if (waited >= timeoutMs) return false;
        Sleep(100);
    }
}

int wmain(int argc, wchar_t** argv)
{
    bool watchdog = argc == 5 && _wcsicmp(argv[1], L"watchdog") == 0;
    bool add = (argc == 5 || argc == 6) && _wcsicmp(argv[1], L"add") == 0;
    if (!watchdog && !add)
    {
        wprintf(L"Uso: ConsoleDisplayTest.exe add <ancho> <alto> <hz> [segundos] | watchdog <ancho> <alto> <hz>\n");
        return 2;
    }
    OSMS_CD_ADD_IN in{ OSMS_CD_VERSION, static_cast<uint32_t>(_wtoi(argv[2])), static_cast<uint32_t>(_wtoi(argv[3])),
                       static_cast<uint32_t>(_wtoi(argv[4])), watchdog ? 2000u : 3000u };
    int seconds = add && argc == 6 ? _wtoi(argv[5]) : 10;

    HANDLE dev = Open();
    if (dev == INVALID_HANDLE_VALUE)
    {
        wprintf(L"FALLO: no se puede abrir OsmsConsoleDisplay (%lu): ¿instalado? ¿como administrador?\n", GetLastError());
        return 1;
    }
    OSMS_CD_ADD_OUT out{};
    if (!Io(dev, IOCTL_OSMS_CD_ADD, &in, sizeof in, &out, sizeof out))
    {
        wprintf(L"FALLO: ADD %lux%lu@%lu (%lu)\n", in.Width, in.Height, in.RefreshHz, GetLastError());
        return 1;
    }
    wprintf(L"Pantalla creada: adaptador %08X:%08X, target %u\n", out.AdapterLuidHigh, out.AdapterLuidLow, out.TargetId);

    int failures = 0;
    UINT32 w = 0, h = 0;
    double hz = 0;
    if (!WaitActive(out, true, 5000, &w, &h, &hz)) { wprintf(L"FALLO: Windows no la activó en 5 s\n"); ++failures; }
    else
    {
        wprintf(L"Activa en la consola: %ux%u @ %.2f Hz\n", w, h, hz);
        if (w != in.Width || h != in.Height) { wprintf(L"FALLO: modo distinto del pedido\n"); ++failures; }
    }

    if (watchdog)
    {
        // Sin PING: el driver la tiene que quitar a los 2 s.
        if (!WaitActive(out, false, 5000, &w, &h, &hz)) { wprintf(L"FALLO: el perro guardián no la quitó\n"); ++failures; }
        else wprintf(L"El perro guardián la quitó.\n");
        if (Io(dev, IOCTL_OSMS_CD_PING, nullptr, 0, nullptr, 0)) { wprintf(L"FALLO: PING sin pantalla devolvió bien\n"); ++failures; }
    }
    else
    {
        for (int i = 0; i < seconds; ++i)
        {
            Sleep(1000);
            if (!Io(dev, IOCTL_OSMS_CD_PING, nullptr, 0, nullptr, 0)) { wprintf(L"FALLO: PING (%lu)\n", GetLastError()); ++failures; break; }
        }
        if (!ActiveMode(out, &w, &h, &hz)) { wprintf(L"FALLO: se perdió con PING cada segundo\n"); ++failures; }
        if (!Io(dev, IOCTL_OSMS_CD_REMOVE, nullptr, 0, nullptr, 0)) { wprintf(L"FALLO: REMOVE (%lu)\n", GetLastError()); ++failures; }
        else if (!WaitActive(out, false, 5000, &w, &h, &hz)) { wprintf(L"FALLO: sigue activa tras REMOVE\n"); ++failures; }
        else wprintf(L"Quitada.\n");
    }
    CloseHandle(dev);
    wprintf(failures ? L"%d fallo(s)\n" : L"OK\n", failures);
    return failures ? 1 : 0;
}
