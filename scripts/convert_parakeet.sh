#!/bin/bash
# convert_parakeet.sh — build a ggml Parakeet model for parakeet-server from NVIDIA's checkpoint.
#
#   scripts/convert_parakeet.sh <whisper_dir> <models_dir> [nvidia/parakeet-tdt-0.6b-v2]
#
# Hugging Face has ready-made ggml files only for Parakeet v3 (ggml-org/parakeet-GGUF).
# The English-only v2 has to be converted from NVIDIA's .nemo checkpoint with whisper.cpp's
# converter, which needs PyTorch. This script does that in a throwaway venv (CPU-only
# PyTorch, ~1 GB of downloads plus the 2.5 GB checkpoint), quantizes to q8_0, and writes:
#
#   <models_dir>/ggml-parakeet-tdt-0.6b-v2-q8_0.bin
#
# <whisper_dir> is the output of build_whisper.sh (it needs bin/parakeet-quantize and the
# whisper.cpp ref in VERSION). Parakeet v2 is licensed CC-BY-4.0 by NVIDIA.
set -euo pipefail

WHISPER_DIR="${1:?usage: $0 <whisper_dir> <models_dir> [hf_repo]}"
MODELS_DIR="${2:?usage: $0 <whisper_dir> <models_dir> [hf_repo]}"
REPO="${3:-nvidia/parakeet-tdt-0.6b-v2}"
NAME="${REPO#*/}"                       # parakeet-tdt-0.6b-v2
case "$NAME" in parakeet-*) ;; *) echo "Not a Parakeet repository: $REPO" >&2; exit 2 ;; esac
WHISPER_CPP_REF=$(cat "$WHISPER_DIR/VERSION" 2> /dev/null || echo v1.9.4)
QUANTIZE="$WHISPER_DIR/bin/parakeet-quantize"
[ -x "$QUANTIZE" ] || { echo "No parakeet-quantize in $WHISPER_DIR/bin (re-run build_whisper.sh)" >&2; exit 1; }
OUT="$MODELS_DIR/ggml-$NAME-q8_0.bin"
[ -f "$OUT" ] && { echo "$OUT already exists"; exit 0; }

WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$MODELS_DIR" "$WORK/src" "$WORK/tools"

echo "==> Downloading $REPO checkpoint"
curl -fL --progress-bar -o "$WORK/src/model.nemo" "https://huggingface.co/$REPO/resolve/main/$NAME.nemo"

echo "==> Fetching whisper.cpp $WHISPER_CPP_REF's converter"
curl -fsSL -o "$WORK/tools/convert-parakeet-to-ggml.py" \
    "https://raw.githubusercontent.com/ggerganov/whisper.cpp/$WHISPER_CPP_REF/models/convert-parakeet-to-ggml.py"

echo "==> Installing PyTorch (CPU) in a temporary venv"
python3 -m venv "$WORK/venv"
"$WORK/venv/bin/pip" install -q --index-url https://download.pytorch.org/whl/cpu torch
"$WORK/venv/bin/pip" install -q pyyaml numpy

echo "==> Converting to ggml (f16), then quantizing to q8_0"
"$WORK/venv/bin/python" -I "$WORK/tools/convert-parakeet-to-ggml.py" \
    --model "$WORK/src/model.nemo" --out-dir "$WORK" --out-name f16.bin > /dev/null
"$QUANTIZE" "$WORK/f16.bin" "$WORK/q8_0.bin" q8_0 > /dev/null 2>&1
mv "$WORK/q8_0.bin" "$OUT"
echo "==> $OUT ($(du -h "$OUT" | cut -f1))"
