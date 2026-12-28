@echo off
rem Python cannot delete itself while it runs, so a copy in the temp folder does the work.
rem The last block is read as a whole: this file is gone by the time it ends, so (goto) leaves the batch
rem without looking for it again, and the last command hands the exit code on.
setlocal
set "HERE=%~dp0"
set "RUN=%TEMP%\emuwarden-uninstall-%RANDOM%%RANDOM%"
robocopy "%HERE%python-env\Scripts" "%RUN%\python" /E /XD site-packages __pycache__ >nul
robocopy "%HERE%setup" "%RUN%\app\setup" /E /XD __pycache__ >nul
robocopy "%HERE%mcp" "%RUN%\app\mcp" emuwarden_paths.py >nul
cd /d "%TEMP%"
setlocal EnableDelayedExpansion
(
  "!RUN!\python\python.exe" -I -B "!RUN!\app\setup\main.py" uninstall --root "!HERE!." %*
  set "CODE=!ERRORLEVEL!"
  rd /s /q "!RUN!"
  for %%C in (!CODE!) do (goto) 2>nul & cmd /d /c exit %%C
)
