@echo off
rem Compila telemetry.dll (x64) em native\build\
rem Requer MinGW-w64 x64 (ex.: winget install BrechtSanders.WinLibs.POSIX.UCRT)
rem ou MSVC (Developer Command Prompt x64).
rem
rem Flags de determinismo: sem -ffast-math e com -ffp-contract=off, para que o
rem resultado seja bit a bit idêntico ao da implementação C# (e do firmware).
rem Não usamos -march=native: a DLL precisa rodar em QUALQUER notebook x64
rem (inclusive o da apresentação).
setlocal
cd /d "%~dp0"
if not exist build mkdir build

where x86_64-w64-mingw32-gcc >nul 2>nul
if %errorlevel%==0 (
    x86_64-w64-mingw32-gcc -std=c11 -O3 -ffp-contract=off -Wall -Wextra -DTELEMETRY_BUILD_DLL ^
        -shared -static-libgcc -o build\telemetry.dll telemetry.c
    goto :end
)

where cl >nul 2>nul
if %errorlevel%==0 (
    cl /nologo /std:c11 /O2 /fp:precise /W4 /DTELEMETRY_BUILD_DLL /LD telemetry.c /Fe:build\telemetry.dll /Fo:build\
    goto :end
)

echo ERRO: nenhum compilador C x64 encontrado (x86_64-w64-mingw32-gcc ou cl).
exit /b 1

:end
if errorlevel 1 exit /b 1
echo OK: native\build\telemetry.dll
