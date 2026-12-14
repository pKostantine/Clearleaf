@echo off
setlocal enabledelayedexpansion
cd /d "%~dp0"

echo.
echo  ============================================
echo   Clearleaf - Windows build
echo  ============================================
echo.

where dotnet >nul 2>&1
if errorlevel 1 (
    echo  [X] The .NET 10 SDK is required: https://dotnet.microsoft.com/download
    pause
    exit /b 1
)

if not exist "build" mkdir "build"
dotnet msbuild "src\Clearleaf\Clearleaf.csproj" -nologo -getProperty:Version > "build\version.txt"
if errorlevel 1 goto :fail
set "VER="
set /p VER=<"build\version.txt"
if not defined VER goto :fail
echo  Version !VER!

rem Never reuse an old freeze: always publish into an empty folder.
if exist "dist\Clearleaf" rmdir /s /q "dist\Clearleaf"

echo  Publishing (self-contained, ReadyToRun)...
dotnet publish "src\Clearleaf\Clearleaf.csproj" -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -o "dist\Clearleaf" -nologo -v:quiet
if errorlevel 1 goto :fail
if not exist "dist\Clearleaf\Clearleaf.exe" goto :fail
if not exist "dist\Clearleaf\pdfium.dll" (
    echo  [X] pdfium.dll is missing from the build.
    goto :fail
)

rem The app is a GUI exe, so the self-test reports through a file and its exit code.
rem start /wait makes cmd wait for a GUI process and pass back its exit code.
echo  Running self-test...
if exist "build\selftest.txt" del /q "build\selftest.txt"
start "" /wait "dist\Clearleaf\Clearleaf.exe" --selftest "%CD%\build\selftest.txt"
set "RC=!errorlevel!"
if not exist "build\selftest.txt" (
    echo  [X] The self-test produced no report: the app did not start.
    goto :fail
)
type "build\selftest.txt"
if not "!RC!"=="0" goto :fail
findstr /x /c:"RESULT PASS" "build\selftest.txt" >nul || goto :fail
findstr /x /c:"VERSION !VER!" "build\selftest.txt" >nul || (
    echo  [X] The built app reports a different version than the source.
    goto :fail
)

<nul set /p "=!VER!" > "dist\Clearleaf\VERSION.txt"
echo.
echo  Done: dist\Clearleaf\Clearleaf.exe  (version !VER!)
echo.
pause
exit /b 0

:fail
echo.
echo  [X] Build failed. See the lines above.
echo.
pause
exit /b 1
