@echo off
set D=%LOCALAPPDATA%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files\pyprobe\python.exe" -m pip download --no-deps six && echo PROBE-OK
