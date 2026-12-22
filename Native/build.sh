#!/usr/bin/env bash
set -euo pipefail
export PATH="/c/msys64/ucrt64/bin:/usr/bin:$PATH"
DIR="$(cd "$(dirname "$0")" && pwd)"

if [[ -z "${CC:-}" ]]; then
    if [[ -x "/c/msys64/ucrt64/bin/gcc" ]]; then
        CC="/c/msys64/ucrt64/bin/gcc"
    elif command -v x86_64-w64-mingw32-gcc >/dev/null 2>&1; then
        CC="x86_64-w64-mingw32-gcc"
    else
        CC="gcc"
    fi
fi

if ! printf '#include <stdio.h>\n' | "$CC" -dM -E - | grep -q '_UCRT'; then
    echo "ERROR: $CC does not target UCRT (_UCRT not defined); use MSYS2 UCRT64 gcc." >&2
    exit 1
fi

build_dll() {
    local name="$1"
    local src="$2"
    local out="$DIR/$name"

    "$CC" -O2 -Wall -Wextra -Werror -shared -static-libgcc \
        -o "$out" \
        "$DIR/$src" \
        -Wl,--strip-all

    if command -v objdump >/dev/null 2>&1; then
        if objdump -p "$out" | grep -qi 'msvcrt\.dll'; then
            echo "ERROR: $name unexpectedly imports msvcrt.dll!" >&2
            exit 1
        fi
    elif command -v llvm-objdump >/dev/null 2>&1; then
        if llvm-objdump -p "$out" | grep -qi 'msvcrt\.dll'; then
            echo "ERROR: $name unexpectedly imports msvcrt.dll!" >&2
            exit 1
        fi
    fi

    echo "Built $out ($(wc -c < "$out") bytes)"
}

# SPT 5.0 (IL2CPP + CoreCLR .NET 10) uses CoreCLR EventListener for live allocation profiling;
# only OdtHangWatch.dll is required natively.
build_dll "OdtHangWatch.dll" "OdtHangWatch.c"
