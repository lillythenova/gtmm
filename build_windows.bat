@echo off
setlocal

set "SCRIPT_DIR=%~dp0"
set "PROJECT=%SCRIPT_DIR%gtmm\gtmm.csproj"
set "INSTALLER_PROJECT=%SCRIPT_DIR%gtmm.Installer\gtmm.Installer.csproj"

call :publish win-x64
if errorlevel 1 exit /b %errorlevel%

call :publish win-arm64
if errorlevel 1 exit /b %errorlevel%

echo.
echo Windows single-file builds and installers completed under "%SCRIPT_DIR%dist".
exit /b 0

:publish
set "RUNTIME=%~1"
set "OUTPUT=%SCRIPT_DIR%dist\%RUNTIME%"
set "SETUP_OUTPUT=%SCRIPT_DIR%dist\%RUNTIME%-setup"
set "PAYLOAD_GZ=%TEMP%\gtmm-payload-%RUNTIME%-%RANDOM%.gz"
if exist "%OUTPUT%" rmdir /s /q "%OUTPUT%"
if exist "%SETUP_OUTPUT%" rmdir /s /q "%SETUP_OUTPUT%"

echo.
echo Publishing %RUNTIME%...
dotnet publish "%PROJECT%" --configuration Release --runtime "%RUNTIME%" --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false --output "%OUTPUT%"
if errorlevel 1 exit /b %errorlevel%

del /q "%OUTPUT%\*.pdb" 2>nul
if not exist "%OUTPUT%\gtmm.exe" (
    echo Expected executable was not created: "%OUTPUT%\gtmm.exe"
    exit /b 1
)

echo Compressing %RUNTIME% payload for Windows installer...
set "GTMM_SRC=%OUTPUT%\gtmm.exe"
set "GTMM_DST=%PAYLOAD_GZ%"
powershell -NoProfile -Command "$src = [System.IO.File]::OpenRead($env:GTMM_SRC); try { $dst = [System.IO.File]::Create($env:GTMM_DST); try { $gz = New-Object System.IO.Compression.GZipStream($dst, [System.IO.Compression.CompressionLevel]::Optimal); try { $src.CopyTo($gz) } finally { $gz.Dispose() } } finally { $dst.Dispose() } } finally { $src.Dispose() }"
set "EXIT_CODE=%errorlevel%"
if not "%EXIT_CODE%"=="0" (
    del /q "%PAYLOAD_GZ%" 2>nul
    exit /b %EXIT_CODE%
)

echo Publishing %RUNTIME% Windows installer...
dotnet publish "%INSTALLER_PROJECT%" --configuration Release --runtime "%RUNTIME%" --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -p:GtmmPayloadPath="%PAYLOAD_GZ%" --output "%SETUP_OUTPUT%"
set "EXIT_CODE=%errorlevel%"
del /q "%PAYLOAD_GZ%" 2>nul
if not "%EXIT_CODE%"=="0" exit /b %EXIT_CODE%

del /q "%SETUP_OUTPUT%\*.pdb" 2>nul
if not exist "%SETUP_OUTPUT%\gtmm-setup.exe" (
    echo Expected installer executable was not created: "%SETUP_OUTPUT%\gtmm-setup.exe"
    exit /b 1
)
exit /b 0
