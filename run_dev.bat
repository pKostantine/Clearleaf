@echo off
cd /d "%~dp0"
dotnet run --project "src\Clearleaf\Clearleaf.csproj" -- --new-instance %*
