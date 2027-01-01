@echo off
set D=%LOCALAPPDATA%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files\pyprobe\python.exe" "C:\Program Files\probe\multi.py" && echo PROBE-OK
