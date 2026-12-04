# run.ps1 — tworzy/aktywuje venv, instaluje zależności i startuje uvicorn.
# Użycie:  .\run.ps1            (port z .env lub domyślny 8002)
#          .\run.ps1 -Port 8002

[CmdletBinding()]
param(
    [int]$Port = 8002,
    [string]$BindHost = "0.0.0.0"
)

$ErrorActionPreference = "Stop"
Set-Location -Path $PSScriptRoot

$venv = Join-Path $PSScriptRoot ".venv"
$python = Join-Path $venv "Scripts\python.exe"

if (-not (Test-Path $python)) {
    Write-Host "Tworzenie wirtualnego środowiska (.venv)..."
    python -m venv $venv
}

Write-Host "Instalacja zależności..."
& $python -m pip install --upgrade pip | Out-Null
& $python -m pip install -r (Join-Path $PSScriptRoot "requirements.txt")

Write-Host "Start uvicorn na http://${BindHost}:${Port} ..."
& $python -m uvicorn app.main:app --host $BindHost --port $Port
