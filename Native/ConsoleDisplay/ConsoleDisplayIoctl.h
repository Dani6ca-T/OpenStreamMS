// ConsoleDisplayIoctl.h — contrato entre OpenStreamMS (Services\Seats\VirtualDisplay.cs) y el
// driver OsmsConsoleDisplay. Si cambia algo aquí, cambia también VirtualDisplay.cs.
//
// Una sola pantalla a la vez: la parte de la consola cuando un puesto ocupa otra parte del monitor
// principal. Se abre la interfaz OSMS_CONSOLE_DISPLAY_INTERFACE_GUID (solo SYSTEM y
// administradores) y se manda:
//   ADD     crea la pantalla con ese modo (si ya había una, la sustituye) y devuelve su ruta CCD;
//   PING    mantiene viva la pantalla (perro guardián: sin ADD ni PING en WatchdogMs, se quita);
//   REMOVE  la quita.
// Todas son METHOD_BUFFERED y FILE_ANY_ACCESS (la seguridad la pone el INF en el dispositivo).
#pragma once

#ifdef __cplusplus
#include <cstdint>
#else
#include <stdint.h>
#endif

// {8C3F5B6E-2D41-4E7A-9B15-6A0F3C2D9E47}
#ifdef DEFINE_GUID
DEFINE_GUID(OSMS_CONSOLE_DISPLAY_INTERFACE_GUID,
            0x8c3f5b6e, 0x2d41, 0x4e7a, 0x9b, 0x15, 0x6a, 0x0f, 0x3c, 0x2d, 0x9e, 0x47);
#endif

#define OSMS_CD_CTL(fn) ((0x22u << 16) | ((fn) << 2))   // FILE_DEVICE_UNKNOWN, METHOD_BUFFERED, FILE_ANY_ACCESS
#define IOCTL_OSMS_CD_ADD    OSMS_CD_CTL(0x900)
#define IOCTL_OSMS_CD_REMOVE OSMS_CD_CTL(0x901)
#define IOCTL_OSMS_CD_PING   OSMS_CD_CTL(0x902)

#define OSMS_CD_VERSION 1

// Límites que acepta el driver (fuera de ellos ADD devuelve STATUS_INVALID_PARAMETER).
#define OSMS_CD_MIN_SIDE 320
#define OSMS_CD_MAX_SIDE 8192
#define OSMS_CD_MIN_HZ   24
#define OSMS_CD_MAX_HZ   500
// Perro guardián: 0 = sin él (solo pruebas); si no, entre 1 y 60 s.
#define OSMS_CD_MAX_WATCHDOG_MS 60000

#pragma pack(push, 4)
typedef struct OSMS_CD_ADD_IN
{
    uint32_t Version;       // OSMS_CD_VERSION
    uint32_t Width;
    uint32_t Height;
    uint32_t RefreshHz;
    uint32_t WatchdogMs;
} OSMS_CD_ADD_IN;

typedef struct OSMS_CD_ADD_OUT
{
    uint32_t Version;       // OSMS_CD_VERSION
    uint32_t TargetId;      // con el LUID, identifica la ruta CCD (DISPLAYCONFIG_PATH_TARGET_INFO)
    uint32_t AdapterLuidLow;
    int32_t  AdapterLuidHigh;
} OSMS_CD_ADD_OUT;
#pragma pack(pop)

#ifdef __cplusplus
static_assert(sizeof(OSMS_CD_ADD_IN) == 20, "OSMS_CD_ADD_IN: 20 bytes (VirtualDisplay.cs)");
static_assert(sizeof(OSMS_CD_ADD_OUT) == 16, "OSMS_CD_ADD_OUT: 16 bytes (VirtualDisplay.cs)");
#endif
