@echo off
chcp 866 >nul
setlocal
cd /d "%~dp0src\client\VoxaSquad.Client"
echo Сборка self-contained exe (с bundle .NET runtime, ~52 МБ)...
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "%~dp0dist"
if errorlevel 1 (
    echo СБОРКА ПРОВАЛИЛАСЬ
    exit /b 1
)
echo OK: dist\VoxaSquad.Client.exe — standalone, runtime на целевом ПК не нужен.
endlocal
