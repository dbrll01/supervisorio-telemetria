#!/usr/bin/env sh
# Compila telemetry.dll (x64) em native/build/ — equivalente ao build.bat.
set -e
cd "$(dirname "$0")"
mkdir -p build
CC="${CC:-x86_64-w64-mingw32-gcc}"
"$CC" -std=c11 -O3 -ffp-contract=off -Wall -Wextra -DTELEMETRY_BUILD_DLL \
    -shared -static-libgcc -o build/telemetry.dll telemetry.c
echo "OK: native/build/telemetry.dll"
