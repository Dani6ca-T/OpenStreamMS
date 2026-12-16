# OsmsConsoleDisplay

Pantalla virtual de la **consola** para los puestos locales. Cuando un puesto ocupa una parte del
monitor principal, la consola se queda con otra parte con esta pantalla, del mismo tamaño que esa
parte: su escritorio, su barra de tareas, Inicio y las notificaciones miden lo mismo. Un agente la
captura y el presentador la pinta en su parte del monitor físico (ver `docs/puestos-locales.md`).

Antes se usaba SudoVDA (de Apollo), que no se puede redistribuir y que el desinstalador de Apollo
quita; `VirtualDisplay.cs` lo sigue usando si este driver no está.

## Cómo funciona
- Driver IddCx de consola (UMDF 2.31, IddCx 1.4 como mínimo: Windows 10 2004), dispositivo raíz
  `ROOT\OsmsConsoleDisplay`. Sin pantalla hasta que OpenStreamMS la pide.
- Contrato en `ConsoleDisplayIoctl.h`: `ADD` (ancho, alto, Hz, perro guardián) crea la pantalla con
  **un único modo**, el pedido, y devuelve su ruta CCD; `PING` la mantiene viva; `REMOVE` la quita.
  Si OpenStreamMS deja de hacer `PING`, el driver la quita y la consola vuelve a su monitor.
- La interfaz solo la abren SYSTEM y administradores (`Security` en el INF).
- No entrega frames a nadie: consume el swapchain para que DWM componga; la captura la hace
  OpenStreamMS con Desktop Duplication.

## Ficheros
| Fichero | Qué es |
|---|---|
| `Driver.cpp` | El driver. |
| `ConsoleDisplayIoctl.h` | Contrato con `Services/Seats/VirtualDisplay.cs` (lo comprueba `ConsoleDisplayContractTests`). |
| `OsmsConsoleDisplay.inf` | Clase Display, `IndirectKmd`, reflector WUDFRd declarado en el propio INF. |
| `setup/ConsoleDisplaySetup.cpp` | Crea o quita el dispositivo raíz (como devcon). |
| `test/ConsoleDisplayTest.cpp` | `add <ancho> <alto> <hz> [s]` y `watchdog <ancho> <alto> <hz>`. |
| `build.cmd`, `package.ps1`, `install.ps1`, `uninstall.ps1` | Igual que `Native/OsmsPad`. |

## Compilar y probar
```bat
Native\ConsoleDisplay\build.cmd
powershell -File Native\ConsoleDisplay\package.ps1 -Bin Native\ConsoleDisplay\bin -OutDir <pkg>
:: como administrador:
powershell -File <pkg>\install.ps1
<pkg>\ConsoleDisplayTest.exe add 1280 1440 60 5
<pkg>\ConsoleDisplayTest.exe watchdog 1280 1440 60
```
Firma de prueba con un certificado de un solo uso, como OsmsPad: al ser UMDF, carga sin
testsigning. Log del driver en `%ProgramData%\OpenStreamMS\console-display-driver.log` (solo si
existe; lo crea `install.ps1`).
