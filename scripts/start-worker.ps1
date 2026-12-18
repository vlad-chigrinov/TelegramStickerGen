$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot
& (Join-Path $Root '.venv\Scripts\python.exe') -m uvicorn app:app --app-dir (Join-Path $Root 'worker') --host 127.0.0.1 --port 8765 --workers 1
exit $LASTEXITCODE
