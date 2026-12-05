#!/bin/bash
# build_whisper.sh — build whisper-server, parakeet-server and their CLIs from a pinned whisper.cpp.
#
#   scripts/build_whisper.sh <out_dir> [--native | --cuda]
#
# Produces:
#   <out_dir>/bin/whisper-server         the resident transcription server (Whisper models)
#   <out_dir>/bin/whisper-cli            used by the installer to check a model loads
#   <out_dir>/bin/parakeet-server        the resident server for NVIDIA Parakeet models
#                                        (our own, from native/parakeet-server)
#   <out_dir>/bin/parakeet-cli           used by the installer to check a Parakeet model loads
#   <out_dir>/bin/parakeet-quantize      used by convert_parakeet.sh to build Parakeet v2
#   <out_dir>/samples/jfk.wav            short clip for that check
#   <out_dir>/download-ggml-model.sh     whisper.cpp's model downloader
#   <out_dir>/LICENSE                    whisper.cpp's MIT licence
#   <out_dir>/VERSION                    the whisper.cpp ref that was built
#   <out_dir>/BACKEND                    "cpu" or "cuda"
#   <out_dir>/REQUIRES                   /proc/cpuinfo flags the binaries need (portable builds)
#
# Default is a *portable* CPU build for release artifacts: it targets a fixed CPU
# baseline rather than the build machine, and records that baseline in REQUIRES so
# the installer can tell whether a given machine can run it.
#
# --native optimises a CPU build for the current machine. --cuda does the same and
# enables NVIDIA GPU acceleration; it needs the CUDA toolkit (nvcc). CUDA builds
# are tied to the machine's CUDA version, so releases do not ship one: the
# installer runs this script on machines that have an NVIDIA GPU.
set -euo pipefail

WHISPER_CPP_REF="${WHISPER_CPP_REF:-v1.9.4}"
WHISPER_CPP_REPO="${WHISPER_CPP_REPO:-https://github.com/ggerganov/whisper.cpp.git}"
# parakeet-server's source: native/ beside scripts/ in a checkout and in a release tarball.
PARAKEET_SERVER_SRC="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/native/parakeet-server"
[ -f "$PARAKEET_SERVER_SRC/parakeet-server.cpp" ] || {
    echo "parakeet-server source not found at $PARAKEET_SERVER_SRC" >&2; exit 1; }

OUT=""
MODE="portable"
for arg in "$@"; do
    case "$arg" in
        --native) MODE="native" ;;
        --cuda) MODE="cuda" ;;
        -*) echo "Unknown option: $arg" >&2; exit 2 ;;
        *) OUT="$arg" ;;
    esac
done
[ -n "$OUT" ] || { echo "Usage: $0 <out_dir> [--native | --cuda]" >&2; exit 2; }
mkdir -p "$OUT"
OUT=$(cd "$OUT" && pwd)

SRC=$(mktemp -d)
trap 'rm -rf "$SRC"' EXIT

echo "==> Fetching whisper.cpp $WHISPER_CPP_REF"
git clone --quiet --depth 1 --branch "$WHISPER_CPP_REF" "$WHISPER_CPP_REPO" "$SRC/whisper.cpp"
# Build parakeet-server as one of whisper.cpp's examples so it shares its vendored
# httplib/json and audio decoding.
cp -r "$PARAKEET_SERVER_SRC" "$SRC/whisper.cpp/examples/parakeet-server"
sed -i 's|^\( *\)add_subdirectory(parakeet-cli)$|&\n\1add_subdirectory(parakeet-server)|' \
    "$SRC/whisper.cpp/examples/CMakeLists.txt"
grep -q 'add_subdirectory(parakeet-server)' "$SRC/whisper.cpp/examples/CMakeLists.txt" || {
    echo "Could not add parakeet-server to whisper.cpp $WHISPER_CPP_REF's build" >&2; exit 1; }

CMAKE_ARGS=(
    -DCMAKE_BUILD_TYPE=Release
    -DBUILD_SHARED_LIBS=OFF
    -DWHISPER_BUILD_TESTS=OFF
    "-DCMAKE_EXE_LINKER_FLAGS=-static-libstdc++ -static-libgcc"
)
REQUIRES=""
BACKEND="cpu"
case "$MODE" in
    native)
        CMAKE_ARGS+=(-DGGML_NATIVE=ON)
        ;;
    cuda)
        CMAKE_ARGS+=(-DGGML_NATIVE=ON -DGGML_CUDA=ON)
        BACKEND="cuda"
        ;;
    portable)
        CMAKE_ARGS+=(-DGGML_NATIVE=OFF)
        case "$(uname -m)" in
            aarch64|arm64)
                # Cortex-A76 class and newer (Raspberry Pi 5, Jetson Orin, Graviton 2+).
                CMAKE_ARGS+=(-DGGML_CPU_ARM_ARCH=armv8.2-a+dotprod+fp16)
                REQUIRES="asimddp asimdhp"
                ;;
            x86_64)
                # ggml's non-native x86 default: AVX2-era CPUs (Haswell, 2013 and newer).
                REQUIRES="avx avx2 fma f16c"
                ;;
        esac
        ;;
esac

echo "==> Building whisper-server, parakeet-server and their CLIs ($MODE)"
cmake -S "$SRC/whisper.cpp" -B "$SRC/build" "${CMAKE_ARGS[@]}" > /dev/null
cmake --build "$SRC/build" --target whisper-server whisper-cli parakeet-server parakeet-cli parakeet-quantize -j"$(nproc)"

# Nothing is written to <out_dir> until the build has succeeded, so a failed
# rebuild leaves a previous build there intact.
mkdir -p "$OUT/bin" "$OUT/samples"
install -m 755 "$SRC/build/bin/whisper-server" "$OUT/bin/whisper-server"
install -m 755 "$SRC/build/bin/whisper-cli" "$OUT/bin/whisper-cli"
install -m 755 "$SRC/build/bin/parakeet-server" "$OUT/bin/parakeet-server"
install -m 755 "$SRC/build/bin/parakeet-cli" "$OUT/bin/parakeet-cli"
install -m 755 "$SRC/build/bin/parakeet-quantize" "$OUT/bin/parakeet-quantize"
install -m 644 "$SRC/whisper.cpp/samples/jfk.wav" "$OUT/samples/jfk.wav"
install -m 755 "$SRC/whisper.cpp/models/download-ggml-model.sh" "$OUT/download-ggml-model.sh"
install -m 644 "$SRC/whisper.cpp/LICENSE" "$OUT/LICENSE"
echo "$WHISPER_CPP_REF" > "$OUT/VERSION"
echo "$BACKEND" > "$OUT/BACKEND"
echo "$REQUIRES" > "$OUT/REQUIRES"

echo "==> whisper-server and parakeet-server ($BACKEND) written to $OUT/bin"
