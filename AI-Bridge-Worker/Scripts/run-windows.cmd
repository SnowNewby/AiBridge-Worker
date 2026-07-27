@echo off
setlocal
cd /d "%~dp0.."
dotnet run --project AI-Bridge-Worker.csproj
pause
