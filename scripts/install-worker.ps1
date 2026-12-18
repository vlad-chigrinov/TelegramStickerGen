param(
    [ValidateSet('cpu', 'cuda')]
    [string]$Device = 'cpu'
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot
$Python = Join-Path $Root '.venv\Scripts\python.exe'
$Variant = if ($Device -eq 'cuda') { 'cu124' } else { 'cpu' }
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User') + ';' + $env:Path

function Invoke-Checked {
    param([string]$Command, [string[]]$Arguments)
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Command failed (exit $LASTEXITCODE)." }
}

if (-not (Test-Path -LiteralPath $Python)) {
    if (-not (Get-Command py -ErrorAction SilentlyContinue)) {
        throw 'Install Python 3.10 x64 and its Windows launcher first.'
    }
    & py -3.10 -c 'import sys; print(sys.version)'
    if ($LASTEXITCODE -ne 0) { throw 'Python 3.10 x64 is required. Install it alongside your current Python.' }
    Invoke-Checked py @('-3.10', '-m', 'venv', (Join-Path $Root '.venv'))
}

Invoke-Checked $Python @('-m', 'pip', 'install', '--upgrade', 'pip', 'setuptools', 'wheel')
Invoke-Checked $Python @('-m', 'pip', 'install', "torch==2.6.0+$Variant", "torchvision==0.21.0+$Variant", '--index-url', "https://download.pytorch.org/whl/$Variant")
Invoke-Checked $Python @('-m', 'pip', 'install', '--prefer-binary', '-r', (Join-Path $Root 'worker\requirements.txt'))
Invoke-Checked $Python @((Join-Path $PSScriptRoot 'install-matanyone.py'))
Invoke-Checked $Python @('-m', 'pip', 'check')
Invoke-Checked $Python @('-c', 'import sys, torch; assert sys.argv[1] == "cpu" or torch.cuda.is_available(), "CUDA unavailable"; print(torch.__version__)', $Device)
Invoke-Checked ffmpeg @('-version')
Invoke-Checked ffprobe @('-version')
Write-Host "Ready. Run: .\scripts\start-worker.ps1 -Device $Device"
