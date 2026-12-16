# install.ps1 — instala OsmsConsoleDisplay desde el paquete de package.ps1 (como administrador).
#   1) quita una instalación anterior (dispositivo, paquete y su certificado);
#   2) importa OsmsConsoleDisplay.cer en Root y TrustedPublisher del equipo;
#   3) crea el log del driver (lo escribe el WUDFHost, que corre como LOCAL SERVICE);
#   4) crea ROOT\OsmsConsoleDisplay y le instala el driver (ConsoleDisplaySetup.exe).
# El dispositivo no añade ninguna pantalla hasta que OpenStreamMS la pide.
# Log en %ProgramData%\OpenStreamMS\console-display-setup.log. Se deshace con uninstall.ps1.
$ErrorActionPreference = 'Stop'
$pkg = $PSScriptRoot
$log = Join-Path $env:ProgramData 'OpenStreamMS\console-display-setup.log'
New-Item -ItemType Directory -Force (Split-Path $log) | Out-Null
function Log($text) { "$(Get-Date -Format s) $text" | Tee-Object -FilePath $log -Append | Write-Host }

if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Hace falta ejecutarlo como administrador.' }
if ([Environment]::OSVersion.Version.Build -lt 19041) { throw 'OsmsConsoleDisplay necesita Windows 10 2004 (19041) o posterior.' }

& (Join-Path $pkg 'uninstall.ps1') -KeepLog

$cer = Join-Path $pkg 'OsmsConsoleDisplay.cer'
foreach ($store in 'Root', 'TrustedPublisher') {
    Import-Certificate -FilePath $cer -CertStoreLocation "Cert:\LocalMachine\$store" | Out-Null
}
Log 'Certificado de OsmsConsoleDisplay importado en Root y TrustedPublisher.'

$dlog = Join-Path $env:ProgramData 'OpenStreamMS\console-display-driver.log'
New-Item -ItemType File -Force $dlog | Out-Null
icacls $dlog /grant '*S-1-5-19:(M)' /grant '*S-1-5-32-545:(R)' | Out-Null

$output = & (Join-Path $pkg 'ConsoleDisplaySetup.exe') install (Join-Path $pkg 'driver\OsmsConsoleDisplay.inf') 2>&1
$code = $LASTEXITCODE
$output | ForEach-Object { Log $_ }
if ($code -ne 0 -and $code -ne 3010) { throw "ConsoleDisplaySetup install falló ($code)." }
Log "OsmsConsoleDisplay instalado$(if ($code -eq 3010) { ' (hace falta reiniciar)' })."
exit $code
