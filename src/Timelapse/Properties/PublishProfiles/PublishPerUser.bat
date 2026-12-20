@echo off
REM Wrapper batch file to run PublishPerUser.ps1 from Visual Studio or command line
REM Publishes only the per-user version: the SelfContained build and the PerUser MSI (see PublishAll.bat for everything)

cd /d "%~dp0..\.."
powershell -ExecutionPolicy Bypass -NoProfile -File "Properties\PublishProfiles\PublishPerUser.ps1"

if errorlevel 1 (
    echo.
    echo ERROR: PublishPerUser script failed
    exit /b 1
)

echo.
echo ========================================
echo Per-user publishing completed successfully!
echo ========================================
echo.
echo Output file is located in:
echo %CD%\..\..\Installers\bin\Release\TimelapseInstaller-PerUser.msi
echo.
