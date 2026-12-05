@echo off
setlocal
title Jellyfin Library - Windows
if not exist "%~dp0Jellyfin-Library.exe" (
    echo Extract the entire ZIP to a folder before opening Start-Windows.cmd.
    echo Jellyfin-Library.exe must be in the same folder.
    pause
    exit /b 2
)
start "" /wait "%~dp0Jellyfin-Library.exe"
set "code=%ERRORLEVEL%"
if not "%code%"=="0" (
    echo Jellyfin Library stopped with code %code%.
    echo The Samba setup .sh file runs on the Linux server.
    pause
)
exit /b %code%
