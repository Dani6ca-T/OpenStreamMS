# Security policy

OpenStreamMS runs a Windows service as SYSTEM, manages Windows accounts and installs drivers, so
security reports are very welcome.

## Reporting a vulnerability

**Please don't open a public issue.** Use
[**Report a vulnerability**](https://github.com/OpenstreamCo/OpenStreamMultiSeat/security/advisories/new)
(the repository's *Security* tab). Only the maintainers can see the report.

Please include:

- the OpenStreamMS version (**About** in the dashboard) and the Windows edition and build
- what an attacker needs: network access, a normal Windows account, a seat or a stream session…
- the steps to reproduce it and what they achieve

A diagnostic bundle (**Settings → Diagnostics**) can help. It hides the PC name, accounts and e-mail
addresses, but review it before sending it.

Problems in upstream [Sunshine](https://github.com/LizardByte/Sunshine) or
[FreeRDP](https://github.com/FreeRDP/FreeRDP) are best reported there. If the bundled copy or our
changes to it are affected, report it here too.

## Supported versions

Fixes go into the [latest release](https://github.com/OpenstreamCo/OpenStreamMultiSeat/releases/latest).
Older versions don't get separate patches.

## How it is protected today

- **Dashboard and API.** They need the administrator account created on first use, which can only be
  created from the PC's own console. The password is stored as a PBKDF2 hash, repeated failed sign-ins
  are slowed down, and requests that change something are refused when they come from another website.
- **Exceptions to the sign-in.** The console's tray icon, the HUD of a running session and the Steam
  entry of a composite session use a few limited endpoints without the password. The service checks
  which Windows session the calling process belongs to.
- **Network.** By default the dashboard accepts this PC and local addresses only (`PanelAccess: lan`).
  It can be limited to this PC.
- **Secrets on disk.** Settings and session files, which can hold Windows passwords, are readable only
  by SYSTEM and administrators.
- **Updates.** The dashboard downloads the installer from GitHub over HTTPS and checks its size and
  SHA-256 against what GitHub publishes for the release before running it.

## Known limits

- **The dashboard uses plain HTTP.** Someone able to read your network traffic could capture the
  password or the session cookie. Don't expose it to the internet; use a VPN to reach it from outside.
- **The installer is not code-signed**, so Windows SmartScreen may warn about it. You can compare its
  SHA-256 with the one shown next to the file on the release page:
  `Get-FileHash .\OpenStreamMS-Setup-x.x.x.exe`.
- **The project's own drivers use a test certificate**, not one issued through Microsoft.
- **Sessions are separated by Windows accounts.** Sessions that share an account can read each other's
  files. Hiding gamepads from other sessions prevents mixed-up input; it isn't a security boundary.
- **Extensions are third-party code.** Install only the ones you trust.
