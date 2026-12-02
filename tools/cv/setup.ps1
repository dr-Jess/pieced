# Windows version of setup.sh: creates tools\cv\.venv and downloads the MediaPipe pose models.
# Run from PowerShell:   powershell -ExecutionPolicy Bypass -File tools\cv\setup.ps1
# Uses uv if it's installed (https://docs.astral.sh/uv/), else the Python launcher (py) with Python 3.12.
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

if (Get-Command uv -ErrorAction SilentlyContinue) {
    uv venv --python 3.12 .venv
    uv pip install --python .venv\Scripts\python.exe -r requirements.txt
} else {
    py -3.12 -m venv .venv
    .venv\Scripts\python.exe -m pip install --upgrade pip
    .venv\Scripts\python.exe -m pip install -r requirements.txt
}

New-Item -ItemType Directory -Force models | Out-Null
foreach ($m in "lite", "full", "heavy") {
    $url = "https://storage.googleapis.com/mediapipe-models/pose_landmarker/pose_landmarker_$m/float16/latest/pose_landmarker_$m.task"
    Invoke-WebRequest -Uri $url -OutFile "models\pose_landmarker_$m.task"
}
Write-Host "Ready. See README.md for the tools (cd tools\cv first; use .venv\Scripts\python.exe where it says .venv/bin/python)."
