#!/usr/bin/env bash
set -euo pipefail
export PATH="/c/msys64/ucrt64/bin:/usr/bin:$PATH"
DIR="$(cd "$(dirname "$0")" && pwd)"

gcc -O2 -Wall -Wextra -Werror -shared -static-libgcc \
    -o "$DIR/OdtAllocProf.dll" \
    "$DIR/OdtAllocProf.c" \
    -Wl,--strip-all

echo "Built $DIR/OdtAllocProf.dll ($(wc -c < "$DIR/OdtAllocProf.dll") bytes)"
