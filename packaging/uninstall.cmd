@echo off
"%~dp0app\python-env\Scripts\python.exe" -I -B "%~dp0app\setup\main.py" uninstall %*
