@echo off
chcp 866 >nul
setlocal
cd /d "%~dp0src\client\VoxaSquad.Client"
echo Сборка framework-dependent exe (без bundle .NET runtime)...
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "%~dp0dist-lite"
if errorlevel 1 (
    echo СБОРКА ПРОВАЛИЛАСЬ
    exit /b 1
)
echo OK: dist-lite\VoxaSquad.Client.exe
echo ВНИМАНИЕ: на целевом ПК нужна .NET 10 Desktop Runtime.
endlocal
