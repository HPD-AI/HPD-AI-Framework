@echo off
set D=%LOCALAPPDATA%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
powershell.exe -NoProfile -NonInteractive -Command "cmd /c echo hi | Select-String hi" && echo PROBE-OK
