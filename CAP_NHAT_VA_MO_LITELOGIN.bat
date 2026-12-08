@echo off
setlocal
set "PORT=%~dp0ReleaseApp\Portable"
set "VAULT=%LOCALAPPDATA%\LiteLogin\SecurityVault"

tasklist /FI "IMAGENAME eq LiteLogin.exe" 2>NUL | find /I "LiteLogin.exe" >NUL
if %ERRORLEVEL%==0 (
    echo Stopping running LiteLogin.exe cleanly...
    taskkill /IM LiteLogin.exe >nul 2>&1
    timeout /t 2 /nobreak >nul 2>&1
    tasklist /FI "IMAGENAME eq LiteLogin.exe" 2>NUL | find /I "LiteLogin.exe" >NUL
    if %ERRORLEVEL%==0 taskkill /F /IM LiteLogin.exe >nul 2>&1
    timeout /t 1 /nobreak >nul 2>&1
)

if exist "%PORT%\LiteLogin.new.exe" (
    move /Y "%PORT%\LiteLogin.new.exe" "%PORT%\LiteLogin.exe" || goto :err
)
if exist "%PORT%\LiteLogin.new.pdb" (
    move /Y "%PORT%\LiteLogin.new.pdb" "%PORT%\LiteLogin.pdb" >nul 2>&1
)
if exist "%PORT%\litelogin.new.guard" (
    if not exist "%VAULT%" mkdir "%VAULT%" >nul 2>&1
    copy /Y "%PORT%\litelogin.new.guard" "%VAULT%\litelogin.guard" || goto :err
    move /Y "%PORT%\litelogin.new.guard" "%PORT%\litelogin.guard" || goto :err
)

start "" "%PORT%\LiteLogin.exe"
exit /b 0

:err
echo Failed to update LiteLogin (file locked?). Close LiteLogin.exe and retry.
pause
exit /b 1
