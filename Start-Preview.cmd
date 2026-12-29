@echo off
setlocal
cd /d "%~dp0"
set "ASPNETCORE_ENVIRONMENT=Development"
set "DOTNET_ENVIRONMENT=Development"
set "Authentication__AllowDevelopmentLogin=true"
set "ItemEyez__SettingsPath=%LOCALAPPDATA%\ItemEyez\preview\no-settings.json"
set "ItemEyez__DataPath=%LOCALAPPDATA%\ItemEyez\preview\data"
set "ITEMEYEZ_API_URL=http://127.0.0.1:5272"
echo ItemEyez local preview - sample data only
echo Open %ITEMEYEZ_API_URL% in a browser or enter it in the desktop app.
echo Close this window or press Ctrl+C to stop the preview.
if exist "artifacts\website\ItemEyez.Web.exe" (
    cd /d "artifacts\website"
    ItemEyez.Web.exe --urls "%ITEMEYEZ_API_URL%"
) else (
    dotnet run --no-launch-profile --project ItemEyez.Web -- --urls "%ITEMEYEZ_API_URL%"
)
if errorlevel 1 pause
