@echo off
setlocal
cd /d "%~dp0"

REM VoxaSquad server — Windows launcher (development)
REM Uses the project venv (server\.venv). Creates it on first run.

if not defined VOXA_PORT set VOXA_PORT=56921

if not exist ".venv\Scripts\python.exe" (
    echo [1/2] Creating virtual environment ^(.venv^)...
    python -m venv .venv
    if errorlevel 1 (
        echo.
        echo ERROR: python not found in PATH.
        echo Install Python 3.12+ from https://www.python.org/downloads/
        echo and tick "Add python.exe to PATH" during installation.
        pause
        exit /b 1
    )
    echo [2/2] Installing dependencies...
    .venv\Scripts\python.exe -m pip install -r requirements.txt
    if errorlevel 1 (
        echo.
        echo ERROR: pip install failed. Check your internet connection.
        pause
        exit /b 1
    )
)

echo.
echo ====================================
echo   VoxaSquad server
echo   URL:  http://127.0.0.1:%VOXA_PORT%
echo   Ctrl+C to stop
echo ====================================
echo.

.venv\Scripts\python.exe -m app

echo.
echo Server stopped.
pause
endlocal
