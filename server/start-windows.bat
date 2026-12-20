@echo off
chcp 866 >nul
setlocal
cd /d "%~dp0"

REM ==========================================
REM  VoxaSquad server - Windows запуск
REM  Опционально: start-windows.bat [порт]
REM  Пример:      start-windows.bat 60000
REM ==========================================

set PORT=56921
if not "%~1"=="" set PORT=%~1
set VOXA_PORT=%PORT%

if not exist ".venv\Scripts\python.exe" (
    echo [1/2] Создание виртуального окружения (.venv)...
    python -m venv .venv
    if errorlevel 1 (
        echo.
        echo ОШИБКА: python не найден в PATH.
        echo Установите Python 3.12+ с https://www.python.org/downloads/
        echo и отметьте "Add python.exe to PATH" при установке.
        pause
        exit /b 1
    )
    echo [2/2] Установка зависимостей...
    .venv\Scripts\python.exe -m pip install -r requirements.txt
    if errorlevel 1 (
        echo.
        echo ОШИБКА: pip install не удался. Проверьте соединение.
        pause
        exit /b 1
    )
)

echo.
echo ====================================
echo   VoxaSquad server
echo   URL:  http://127.0.0.1:%VOXA_PORT%
echo   Ctrl+C для остановки
echo ====================================
echo.

.venv\Scripts\python.exe -m app

echo.
echo Сервер остановлен.
pause
endlocal
