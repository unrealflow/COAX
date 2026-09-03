@echo off
rem Double-click entry for ChatACP.WorkerServer one-shot launcher.
rem Everything is handled by scripts\start-server.ps1 (start / already-running detection).
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0start-server.ps1" %*
