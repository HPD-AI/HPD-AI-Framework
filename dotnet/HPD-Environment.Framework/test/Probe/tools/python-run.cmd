@echo off
set D=%LOCALAPPDATA%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files\pyprobe\python.exe" -c "import subprocess;print(subprocess.run(['cmd','/c','echo hi'],capture_output=True,text=True).stdout)" && echo PROBE-OK
