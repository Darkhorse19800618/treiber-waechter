@echo off
rem Startet die Einrichtung von Treiber-Waechter (fragt nach Administratorrechten).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup\install.ps1"
