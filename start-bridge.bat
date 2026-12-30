@echo off
rem Start before N1MM+. Exit from tray icon.
cd /d "%~dp0"
start "" KyBridge.exe --rig COM6 --cat COM11 --wk COM5
