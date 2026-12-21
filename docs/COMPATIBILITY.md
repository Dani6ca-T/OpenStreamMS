# Compatibility

What has actually been tested, and by whom. Last reviewed: 2026-12-22 (OpenStreamMS 2.4.1).

| Status | Meaning |
|---|---|
| **Verified** | Tested by the maintainers on the setup described |
| **Community-tested** | A user reported it working in a public issue |
| **Experimental** | Works, but with known gaps or little testing |
| **Not tested** | No result either way. It may work |
| **Not supported** | Known not to work |

A result belongs to the version and setup it was tested on: it isn't a promise for every PC.

## Windows

All of these need the PC to allow several sessions at once; see the notice in the
[README](../README.md#-quick-start).

| Windows | Status | Notes |
|---|---|---|
| 11 Pro, build 26300 | **Verified** | Main development PC: sessions and local seats |
| 11 Home | **Experimental** | Used by a reporter with a local seat; elevated apps froze it ([#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101)) |
| 10 Home 22H2 | **Verified** | In a virtual machine without a real GPU, since 2.3.0 |
| 10 Pro 22H2 | **Community-tested** | With a dedicated GPU, since 2.3.0 ([#56](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/56), [#80](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/80)) |
| Windows Server | **Not tested** | |
| Windows on ARM | **Not tested** | The drivers are built for x64 only |

## Graphics cards

| GPU | Status | Notes |
|---|---|---|
| AMD Radeon RX 9060 XT | **Verified** | Main development PC |
| NVIDIA GeForce RTX 5060 | **Community-tested** | Isolated sessions on Windows 11, 2.3.1 ([#129](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/129)) |
| Intel | **Not tested** | |
| Laptops with two GPUs | **Not tested** | No confirmed result with the RemoteIdd display |

A seat's monitor must be connected to the same GPU the sessions use.

## Gamepads

| Gamepad | Status | Notes |
|---|---|---|
| GameSir, wireless receiver in Xbox 360 mode | **Verified** | On a local seat |
| Xbox Series over Bluetooth | **Verified** | With an ESP32 board emulating the controller, input and rumble (2.4.0) |
| Xbox Elite 2, cable and Bluetooth | **Community-tested** | 2.4.0 ([#11](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/11)) |
| Flydigi Apex 4, cable and receiver | **Community-tested** | 2.4.0. In DInput mode it reconnected for about a minute before settling ([#11](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/11)) |
| Generic USB gamepads | **Community-tested** | 2.4.0 ([#11](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/11)) |
| DualSense over Bluetooth | **Not tested** | |

## Display features

| Feature | Status | Notes |
|---|---|---|
| RemoteIdd display | **Experimental** | Optional; uses a test certificate |
| HDR in isolated sessions | **Experimental** | Seen working on Windows 11. Windows 10 stays in SDR |
| Composite sessions | **Experimental** | |

## Known limitations

- **Graphics tablets plugged into the PC** don't reach sessions: Windows only gives them to the
  console. Through the Moonlight client the pen works, but tilt was not recognized
  ([#132](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/132)).
- **Relative mouse in some games.** Kingdom Come: Deliverance II barely turns the camera inside an
  isolated session ([#121](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/121)).
- **Elevated apps can freeze a session**, and a seat with a password can stay on a lock screen without
  a password field on some PCs. Under investigation
  ([#101](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/101)).
- **Windows 10:** a normal Remote Desktop connection to the PC drops the sessions that use the
  RemoteIdd display. They come back once it closes
  ([#80](https://github.com/OpenstreamCo/OpenStreamMultiSeat/issues/80)).
- **Bluetooth keyboards** can't be given to a local seat.
- **Anti-cheat and DRM.** Some anti-cheat systems may reject a seat's input, and DRM-protected video
  is black.

## Add your setup

Tell us in [Discussions](https://github.com/OpenstreamCo/OpenStreamMultiSeat/discussions): OpenStreamMS
version, Windows edition and build (`winver`), GPU and driver, client or gamepad, what you tried and
for how long. Results that didn't work are just as useful.
