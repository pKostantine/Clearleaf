@echo off
setlocal enabledelayedexpansion
cd /d "%~dp0"

echo.
echo  ============================================
echo   Clearleaf - Windows installer
echo  ============================================
echo.

rem Always rebuild so the installer can never wrap a stale build.
call build.bat < nul
if errorlevel 1 goto :fail
if not exist "dist\Clearleaf\Clearleaf.exe" goto :fail
if not exist "dist\Clearleaf\VERSION.txt" goto :fail

set "CLVER="
set /p CLVER=<"dist\Clearleaf\VERSION.txt"
if not defined CLVER goto :fail

powershell -NoProfile -Command "if ((Get-Item 'dist\Clearleaf\Clearleaf.exe').VersionInfo.ProductVersion -notlike '!CLVER!*') { exit 1 }"
if errorlevel 1 (
    echo  [X] Clearleaf.exe does not carry version !CLVER!.
    goto :fail
)

set "ISCC="
set "PF86=%ProgramFiles(x86)%"
if exist "%PF86%\Inno Setup 6\ISCC.exe" set "ISCC=%PF86%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if not defined ISCC for /f "delims=" %%I in ('where ISCC.exe 2^>nul') do set "ISCC=%%I"

if not defined ISCC (
    echo  [X] Inno Setup 6 is not installed.
    echo      Install it with:  winget install JRSoftware.InnoSetup
    echo      then run make_installer.bat again.
    pause
    exit /b 1
)

del /q "dist\Clearleaf-Setup-*.exe" >nul 2>&1
"%ISCC%" /Q "/DAppVersion=!CLVER!" "installer\Clearleaf.iss"
if errorlevel 1 goto :fail

if not exist "dist\Clearleaf-Setup-!CLVER!.exe" goto :fail
echo.
echo  Done: dist\Clearleaf-Setup-!CLVER!.exe
echo.
pause
exit /b 0

:fail
echo.
echo  [X] Installer build failed. See the lines above.
echo.
pause
exit /b 1
