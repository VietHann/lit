@echo off
set "PORTABLE_DIR=%~dp0ReleaseApp\Portable"
if exist "%PORTABLE_DIR%\LiteLogin.new.exe" (
    move /y "%PORTABLE_DIR%\LiteLogin.new.exe" "%PORTABLE_DIR%\LiteLogin.exe" >nul 2>&1
    if exist "%PORTABLE_DIR%\litelogin.new.guard" (
        copy /y "%PORTABLE_DIR%\litelogin.new.guard" "%LOCALAPPDATA%\LiteLogin\SecurityVault\litelogin.guard" >nul 2>&1
        move /y "%PORTABLE_DIR%\litelogin.new.guard" "%PORTABLE_DIR%\litelogin.guard" >nul 2>&1
    )
)
start "" "%PORTABLE_DIR%\LiteLogin.exe"
