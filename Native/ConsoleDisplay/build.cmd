@echo off
:: Compila OsmsConsoleDisplay sin instalar el WDK: usa el mismo paquete NuGet de
:: Microsoft.Windows.WDK.x64 que RemoteIdd (Native\RemoteIdd\build.cmd lo descarga la primera vez).
:: Uso: build.cmd [carpeta de salida]
::   1) compila ConsoleDisplaySetup.exe y test\ConsoleDisplayTest.exe
::   2) compila OsmsConsoleDisplay.dll (UMDF 2.31 + IddCx 1.4, como RemoteIdd: carga en Windows 10 2004)
::   3) sella y valida OsmsConsoleDisplay.inf
:: No firma ni instala nada.
setlocal
set OUT=%~1
if "%OUT%"=="" set OUT=%~dp0bin
if not exist "%OUT%" mkdir "%OUT%"

set WDKVER=10.0.26100.6584
set W=%LOCALAPPDATA%\OpenStreamMS\wdk-nuget\%WDKVER%\c
set WINC=%W%\Include\10.0.26100.0
set WLIB=%W%\Lib\10.0.26100.0\um\x64

set VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe
set VSDIR=
for /f "usebackq delims=" %%i in (`call "%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set VSDIR=%%i
if not defined VSDIR (
    echo ERROR: no se encontro MSVC ^(Build Tools con C++^).
    exit /b 1
)
call "%VSDIR%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1

set OBJ=%TEMP%\osms-consoledisplay-obj
if not exist "%OBJ%" mkdir "%OBJ%"

:: ---- 1) instalador del dispositivo y herramienta de prueba ----
cl /nologo /utf-8 /O2 /W4 /WX /EHsc /std:c++17 /MT /DUNICODE /D_UNICODE /Fo"%OBJ%\\" ^
  "%~dp0setup\ConsoleDisplaySetup.cpp" /Fe"%OUT%\ConsoleDisplaySetup.exe" /link setupapi.lib newdev.lib advapi32.lib || exit /b 1
cl /nologo /utf-8 /O2 /W4 /WX /EHsc /std:c++17 /MT /DUNICODE /D_UNICODE /Fo"%OBJ%\\" ^
  "%~dp0test\ConsoleDisplayTest.cpp" /Fe"%OUT%\ConsoleDisplayTest.exe" /link setupapi.lib user32.lib || exit /b 1

:: ---- 2) driver ----
if not exist "%WINC%\um\iddcx\1.10\IddCx.h" (
    echo ERROR: falta el WDK NuGet en %W%: ejecuta antes Native\RemoteIdd\build.cmd.
    exit /b 1
)
:: C4324 sale de las cabeceras de WDF (wdfrequest.h), no del código del driver.
cl /nologo /utf-8 /c /O2 /W4 /WX /wd4324 /EHsc /std:c++17 /MT /GS /guard:cf /Zi /Fo"%OBJ%\\" /Fd"%OBJ%\\" ^
  /DUNICODE /D_UNICODE /D_WINDLL /DWIN32_LEAN_AND_MEAN ^
  /DUMDF_VERSION_MAJOR=2 /DUMDF_VERSION_MINOR=31 /DUMDF_USING_NTSTATUS ^
  /DIDDCX_VERSION_MAJOR=1 /DIDDCX_VERSION_MINOR=10 /DIDDCX_MINIMUM_VERSION_REQUIRED=4 ^
  /I"%WINC%\um\iddcx\1.10" /I"%W%\Include\wdf\umdf\2.31" /I"%WINC%\um" /I"%WINC%\shared" ^
  "%~dp0Driver.cpp" || exit /b 1
link /nologo /DLL /OUT:"%OUT%\OsmsConsoleDisplay.dll" /PDB:"%OUT%\OsmsConsoleDisplay.pdb" /DEBUG /INCREMENTAL:NO /GUARD:CF ^
  /NODEFAULTLIB:kernel32.lib "%OBJ%\Driver.obj" ^
  "%W%\Lib\wdf\umdf\x64\2.31\WdfDriverStubUm.lib" "%WLIB%\iddcx\1.10\iddcxstub.lib" ^
  OneCoreUAP.lib d3d11.lib dxgi.lib avrt.lib ntdll.lib || exit /b 1
del /q "%OUT%\OsmsConsoleDisplay.lib" "%OUT%\OsmsConsoleDisplay.exp" 2>nul

:: ---- 3) INF sellado y validado (/u, como RemoteIdd: el reflector WUDFRd va declarado en el INF) ----
copy /y "%~dp0OsmsConsoleDisplay.inf" "%OUT%\OsmsConsoleDisplay.inf" >nul
:: Fecha UTC (Inf2Cat compara con UTC; ver Native\RemoteIdd\build.cmd).
for /f %%d in ('powershell -NoProfile -Command "(Get-Date).ToUniversalTime().ToString('MM/dd/yyyy', [Globalization.CultureInfo]::InvariantCulture)"') do set DRIVER_DATE=%%d
"%W%\bin\10.0.26100.0\x64\stampinf.exe" -f "%OUT%\OsmsConsoleDisplay.inf" -a amd64 -u 2.31.0 -d %DRIVER_DATE% -v 0.1.0.0 >nul || exit /b 1
"%W%\tools\10.0.26100.0\x64\infverif.exe" /u "%OUT%\OsmsConsoleDisplay.inf" || exit /b 1

echo OsmsConsoleDisplay compilado en %OUT% (sin firmar, sin instalar).
exit /b 0
