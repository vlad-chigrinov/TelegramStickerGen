#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PYTHON="${PYTHON:-python3.10}"
DEVICE="${1:-cuda}"
case "$DEVICE" in
  cpu) TORCH_VARIANT=cpu ;;
  cuda) TORCH_VARIANT=cu124 ;;
  *) echo "Usage: $0 [cpu|cuda]" >&2; exit 1 ;;
esac
"$PYTHON" -m venv "$ROOT/.venv"
PY="$ROOT/.venv/bin/python"
"$PY" -m pip install --upgrade pip setuptools wheel
"$PY" -m pip install "torch==2.6.0+$TORCH_VARIANT" "torchvision==0.21.0+$TORCH_VARIANT" --index-url "https://download.pytorch.org/whl/$TORCH_VARIANT"
"$PY" -m pip install --prefer-binary -r "$ROOT/worker/requirements.txt"
"$PY" "$ROOT/scripts/install-matanyone.py"
"$PY" -m pip check
"$PY" -c 'import sys, torch; assert sys.argv[1] == "cpu" or torch.cuda.is_available(), "CUDA unavailable"; print(torch.__version__)' "$DEVICE"
ffmpeg -version | head -n 1
echo "Готово. Запустите bash scripts/start-worker.sh"
