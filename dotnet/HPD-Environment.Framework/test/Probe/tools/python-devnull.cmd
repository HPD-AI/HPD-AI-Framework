@echo off
set D=%TEMP%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files\pyprobe\python.exe" -c "import subprocess;subprocess.run(['cmd','/c','echo hi'],stdout=subprocess.DEVNULL,check=True)" && echo PROBE-OK
