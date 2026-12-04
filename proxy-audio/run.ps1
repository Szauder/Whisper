# run.ps1 — tworzy/aktywuje venv, instaluje zależności i uruchamia NODE-AUDIO (uvicorn).
# Użycie:  .\run.ps1            (host/port z .env lub domyślne 0.0.0.0:8001)
#          .\run.ps1 -Port 8001 -SkipInstall

param(
    [string]$BindHost = "0.0.0.0",
    [int]$Port = 8001,
    [switch]$SkipInstall
)

$ErrorActionPreference = "Stop"
Set-Location -Path $PSScriptRoot

$venvPath = Join-Path $PSScriptRoot ".venv"
$venvPython = Join-Path $venvPath "Scripts\python.exe"

if (-not (Test-Path $venvPython)) {
    Write-Host "Tworzenie wirtualnego srodowiska (.venv)..."
    python -m venv $venvPath
}

Write-Host "Aktywacja .venv..."
& (Join-Path $venvPath "Scripts\Activate.ps1")

if (-not $SkipInstall) {
    Write-Host "Instalacja zaleznosci (requirements.txt)..."
    & $venvPython -m pip install --upgrade pip | Out-Null
    & $venvPython -m pip install -r (Join-Path $PSScriptRoot "requirements.txt")
}

Write-Host "Start NODE-AUDIO na http://${BindHost}:${Port} ..."
& $venvPython -m uvicorn app.main:app --host $BindHost --port $Port
