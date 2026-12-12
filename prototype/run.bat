@echo off
title TxViewer
cd /d "%~dp0.."

where python >nul 2>nul
if errorlevel 1 goto nopython

python "viewer\server.py" %*
goto end

:nopython
echo.
echo   Python not found in PATH.
echo   Use TxViewer.exe instead, or install Python 3.9+.
echo.
pause

:end
