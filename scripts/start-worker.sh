#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
exec "$ROOT/.venv/bin/python" -m uvicorn app:app --app-dir "$ROOT/worker" --host 127.0.0.1 --port 8765 --workers 1
