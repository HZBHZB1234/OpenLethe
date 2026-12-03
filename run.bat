@echo off
REM Build and start the server locally, loopback-only. The LimbusPrivate framework normally
REM starts the published exe itself; this is the standalone path.
setlocal
set CONFIG=Release
set OUT=%~dp0..\_run

where dotnet >nul 2>nul || (
  echo .NET SDK not found. Install the .NET 9 SDK: https://dotnet.microsoft.com/download
  pause & exit /b 1
)

echo Building...
dotnet publish "%~dp0src\OpenLethe.Server\OpenLethe.Server.csproj" -c %CONFIG% -f net9.0 ^
  --self-contained false -o "%OUT%" || (pause & exit /b 1)

set ASPNETCORE_URLS=http://127.0.0.1:8080
set ASPNETCORE_ENVIRONMENT=Production
echo Starting on http://127.0.0.1:8080  (Ctrl+C to stop)
"%OUT%\OpenLethe.Server.exe"
pause
