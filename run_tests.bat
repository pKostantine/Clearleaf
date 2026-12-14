@echo off
setlocal
cd /d "%~dp0"
if not exist "build" mkdir "build"
dotnet build "src\Clearleaf\Clearleaf.csproj" -c Debug -nologo -v:quiet || exit /b 1
start "" /wait "src\Clearleaf\bin\Debug\net10.0-windows\win-x64\Clearleaf.exe" --selftest "%CD%\build\selftest-dev.txt"
set RC=%errorlevel%
type "build\selftest-dev.txt"
exit /b %RC%
