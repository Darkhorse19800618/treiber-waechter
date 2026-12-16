@echo off
rem Entfernt Treiber-Waechter wieder.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup\uninstall.ps1"
