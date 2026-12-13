# Asignar dispositivos a una sesión: qué funciona en Windows

Investigación de noviembre de 2026 para asignar a un puesto cualquier dispositivo
(mando, USB genérico…) de forma fiable. Las pruebas se hicieron en Windows 11 Pro 26300
con `tests/DeviceSessionProbe` (ver abajo) sobre un HID USB de fabricante, comprobando
desde la consola (sesión 1, usuario normal), desde la sesión de un puesto (sesión 2,
su usuario `osms-…`) y como SYSTEM en la sesión 0.

## Resultados

### `DEVPKEY_Device_SessionId`: solo oculta, no protege

| `SessionId` | Consola | Puesto | SYSTEM |
|---|---|---|---|
| Sin fijar | lo ve y lo abre | lo ve y lo abre | lo ve y lo abre |
| `= 2` | **no lo ve** (`CM_Locate_DevNode` → CR 13, ni SetupDi ni interfaces) **pero lo abre** por su ruta | lo ve y lo abre | lo ve y lo abre |

- Es solo enumeración: un proceso que ya conoce la ruta del interfaz lo abre sin problema.
- **Windows la borra cada vez que el dispositivo arranca** (reinicio, deshabilitar/habilitar,
  reconexión). Fijada con el dispositivo deshabilitado tampoco sobrevive al habilitarlo:
  habría que volver a fijarla en cada arranque, con una ventana en la que se ve.
- Sirve como complemento (que los juegos de la consola no listen el mando del puesto), no
  como aislamiento.

### Descriptor de seguridad del dispositivo (`SPDRP_SECURITY_SDS`): aísla de verdad

| ACL del nodo y sus hijos | Consola | Puesto | SYSTEM |
|---|---|---|---|
| `D:P(A;;GA;;;SY)(A;;GA;;;<SID del puesto>)` + reinicio | **acceso denegado (5)** | abre | abre |
| `D:P(A;;GA;;;SY)(A;;GA;;;<SID de la consola>)` + reinicio | abre | **acceso denegado (5)** | abre |
| Cambiada **sin reiniciar** | sigue la ACL anterior | sigue la ACL anterior | abre |
| Quitada + reinicio | abre | abre | abre |

- La aplica el gestor de E/S al abrir, para cualquier clase de dispositivo y sin drivers.
- Persiste en el registro (sobrevive a reinicios y reconexiones): hay que anotarla para
  quitarla si el servicio se cae con un puesto encendido.
- Solo cuenta al crear el objeto de dispositivo: **cambiarla exige reiniciar el nodo**, que
  además cierra los handles que tuviera abiertos la otra sesión.
- Es por usuario, no por sesión. Los puestos usan cuentas propias (`osms-…`), así que basta
  con el SID del usuario. Con el mismo usuario en dos sesiones habría que usar el SID de
  inicio de sesión (`S-1-5-5-x-y`), que es único por sesión.
- **No cubre lo que abre un servicio del sistema** en nombre de la sesión: audio
  (audiosrv), cámaras (FrameServer), unidades montadas (el volumen lo monta el sistema y la
  letra de unidad es global), GameInput/Windows.Gaming.Input. Para esos hace falta otro
  camino (audio por puesto, como ya se hace; letras de unidad por sesión; redirección USB).

### Otras vías (sin probar en hardware)

- **HidHide con jail de sesión** (`instancia!N`, driver 1.4.181+): lo que ya usa
  OpenStreamMS para los mandos. Funciona igual que la ACL (decide al abrir, no revoca
  handles), pero solo en las clases que filtra HidHide (HID, XUSB, Xbox One) y depende de un
  driver de terceros.
- **Redirección USB de RDP (URBDRC)**: los componentes de servidor están en Windows 11 Pro,
  pero no está documentado que Pro funcione como servidor, y el cliente FreeRDP en Windows
  depende de UsbDk. Queda para dispositivos que necesiten su driver dentro de la sesión.
- **Filtro UMDF propio** que deniegue aperturas por sesión: viable, pero la ACL da lo mismo
  sin driver.

## Decisión

1. **Mandos**: HidHide como hasta ahora; si no está o no tiene jail de sesión, ACL por
   usuario del puesto como respaldo.
2. **Otros dispositivos USB** asignados a un puesto: ACL por usuario del puesto, aplicada al
   encender (y al conectarse en un puerto de un puesto encendido) y quitada al apagar, con
   reinicio del nodo y registro en disco para restaurar tras una caída.
3. **Almacenamiento, cámaras y audio USB**: avisar en el panel de que la ACL no los aísla
   (los abre un servicio del sistema) hasta tener un mecanismo propio para cada uno.

## Herramienta de prueba

`tests/DeviceSessionProbe` (no forma parte del servicio):

```powershell
dotnet build tests/DeviceSessionProbe -c Release -o <carpeta>\probe
<carpeta>\probe\DeviceSessionProbe.exe list VID_     # nodos, clase, SessionId y puerto
<carpeta>\probe\DeviceSessionProbe.exe probe <id>    # qué ve y qué abre esta sesión
```

`acl-test.ps1` y `session-id-test.ps1` repiten las pruebas de arriba; corren como SYSTEM
(tarea programada) porque fijan propiedades, reinician el dispositivo y lanzan la
comprobación con el token del usuario de cada sesión. Usar un dispositivo de prueba que no
sea el teclado ni el ratón de la consola: se reinicia varias veces.

## Mandos físicos en sesiones de stream

Una sesión de stream (Moonlight/WebRTC) también puede tener mandos físicos de este PC
(menú ⋯ de la sesión → **Mandos físicos**). Mientras está en marcha, el mando solo se ve en
su sesión de Windows y el juego lo lee directamente por USB: sin pasar por el cliente, la red
ni el mando virtual de Sunshine, así que con menos latencia. Útil con el receptor inalámbrico
o el cable del mando junto al PC y la imagen en otra pantalla.

- Lo aplica `GamepadSessionIsolation` con el mismo mecanismo que los puestos (jail de
  HidHide y reinicio del mando al cambiar de sesión). Funciona en caliente: al guardar, al
  arrancar o al parar la sesión, el mando se mueve en la siguiente pasada (≤ 1 s).
- Destino de cada mando: puesto encendido → sesión de stream en marcha → consola.
- Las sesiones locales no lo necesitan (ya corren en la consola).
- `PUT /api/sessions/{id}/gamepads` con `{ "gamepads": [{ "usbPort": "...", "label": "..." }] }`.

## Mandos Bluetooth

Todos los aparatos Bluetooth cuelgan de la radio, que es un solo USB. Con el puerto USB como
clave eran un único dispositivo (el inventario los enseñaba como un mando con el nombre de la
radio), iban todos juntos al mismo puesto o sesión, y lo que se le hacía al puerto se le hacía
a todos: el jail del primer mando, la ACL o el reciclado del puerto del hub caían sobre la radio
entera (teclado y cascos Bluetooth incluidos). Además el enrutador de Raw Input de los puestos
mandaba cualquier teclado o ratón Bluetooth al puesto que tuviera un mando Bluetooth asignado.

Ahora cada aparato Bluetooth tiene su dirección como puerto: `BLUETOOTH(E4:17:D8:97:95:FA)`.
`DeviceTopology` sube desde el nodo y toma como aparato los nodos `BTHENUM\`, `BTHLE\` y
`BTHLEDEVICE\` seguidos que encuentra; la dirección sale de sus ids:

| Nodo | Ejemplo | Dirección |
|---|---|---|
| Aparato (clásico o LE) | `BTHLE\Dev_d4f575b39efb\7&34974384&0&d4f575b39efb` | tras `DEV_` |
| Servicio GATT (LE) | `BTHLEDevice\{00001812-…}_Dev_VID&021915_PID&eeee_REV&0001_d4f575b39efb\…` | al final de la primera parte |
| Servicio clásico | `BTHENUM\{00001124-…}_VID&0002045E_PID&02E0\7&26E1B50A&0&E417D89795FA_C00000000` | antes de `_C…` |

- Raíz del aparato (lo que se oculta junto con el mando): el nodo Bluetooth más alto de la
  cadena. En LE es `BTHLE\Dev_…`, con todos sus servicios; en clásico, el servicio HID
  `BTHENUM\{00001124…}` del que cuelgan sus colecciones. Nunca la radio ni sus enumeradores
  `BTH\MS_…`.
- Si un id no trae la dirección en una forma conocida, el nodo raíz hace de puerto: sigue
  siendo solo de ese aparato.
- Nombre en el inventario: el del nodo `BTHENUM\DEV_…`/`BTHLE\Dev_…` (el que enseña Windows
  en Bluetooth y dispositivos) con el final de la dirección, p. ej. *Xbox Wireless Controller
  (Bluetooth 95:FA)*. Los ratones Bluetooth también salen uno a uno; los teclados no (no
  exponen la interfaz USB "boot" que se usa para reconocer los de verdad).
- Presente: Windows tiene alguna colección HID suya. Un mando LE apagado puede seguir contando
  como presente, porque Windows mantiene sus nodos mientras está emparejado.
- Aislamiento: solo el jail de HidHide de sus nodos HID. No hay USB que pasar a WinUSB ni
  dispositivo compuesto que Steam pueda abrir por su cuenta, y la ACL del dispositivo sobre
  esos nodos se la negaría también a los servicios de Bluetooth de Windows.
- Un mando Bluetooth no se recicla nunca por USB (`UsbPort.Cycle` lo rechaza). Si al moverlo
  de sesión alguien lo tiene abierto y Windows aplaza el reinicio, lo sigue leyendo hasta que se
  apague y se encienda el mando; el jail de los nodos conocidos (`gamepad-nodes.json`) hace que,
  al volver, ya llegue oculto a las demás sesiones. Los mandos Bluetooth se duermen a menudo,
  así que en la práctica basta con que se duerma una vez.
- Un puesto que tenga asignado el puerto de la radio de una versión anterior no lo reserva por
  ACL (se llevaría todos los aparatos Bluetooth): avisa en el log y hay que volver a asignar los
  mandos uno a uno.
- Pruebas: `tests/OpenStreamMS.Tests/BluetoothDeviceTopologyTests.cs`, con un árbol simulado
  de ids reales.
- Panel: un puesto o una sesión de stream con el puerto de la radio o de un hub (de una versión
  anterior) lo enseña como desconectado. Las sesiones de stream en marcha lo avisan en el log.

### Mandos Xbox por Bluetooth

XInput lee los Xbox por Bluetooth (One S, Elite 2, Series) a través de `xinputhid`, el filtro
que Windows pone sobre el servicio HID del aparato (`BTHENUM\{00001124…}` en Bluetooth clásico,
`BTHLEDevice\{00001812…}` en LE; por cable, sobre la colección `HID\VID_045E&PID_02FF&IG_00`;
ver `C:\Windows\INF\xinputhid.inf`), y `xinputhid` solo atiende a la sesión de consola: desde
un puesto o una sesión de stream contesta ERROR_DEVICE_NOT_CONNECTED aunque el dispositivo se abra
(lo mismo que se vio con el perfil Xbox de OsmsPad). DirectInput, SDL y Steam Input sí lo leen.

- Cuando uno de estos mandos (colección HID de mando, Bluetooth, de Microsoft, con `xinputhid`) va
  fuera de la consola, `GamepadSessionIsolation` lo oculta a todas las sesiones (jail sin sesión,
  `instancia!4294967295`) y `XboxBluetoothBridge` lee su colección HID y lo entrega a la sesión
  destino como un X360 de ViGEmBus, como `PadCapture` con los mandos USB. La vibración vuelve al
  mando (informe 0x03). Si también se viera en la sesión, Steam y SDL contarían dos mandos.
- El servicio HID que lleva `xinputhid` se oculta junto con las colecciones del mando y con el
  mismo destino: XInput lo abre a él, y sin su jail la consola seguiría leyendo por XInput un
  mando dado a otra sesión. Al cambiar de destino se reinicia ese servicio (no la radio) para
  cerrar lo que la consola tuviera abierto.
- Formatos de los informes (0x01 de 16 bytes en el firmware 3.x, de más de 16 después; Guide en
  un 0x02 aparte en algunos firmwares; Compartir en el Series) sacados del driver HIDAPI de SDL.
  Los primeros informes se escriben en crudo en el log para poder revisar firmwares nuevos.
- HidHide solo deja abrir un dispositivo oculto a todas las sesiones al proceso System y a los
  de su lista blanca: mientras hay algún puente, `OpenStreamMS.exe` está en la lista blanca y se
  quita con el último (y al arrancar el servicio y al desinstalar, si quedó). La lista blanca vale
  para cualquier proceso del ejecutable, también el icono de la bandeja y el agente de los
  puestos, aunque ninguno abre mandos. Si no se puede poner, los mandos vuelven al jail de su
  sesión, sin mando virtual.
- Hace falta ViGEmBus; sin él se quedan con el jail normal y XInput no los ve fuera de la consola.
- Pruebas: `tests/OpenStreamMS.Tests/XboxBluetoothReportTests.cs`. Sin probar con un mando real
  (tampoco el reinicio del servicio Bluetooth del mando).
