@echo off
set D=%LOCALAPPDATA%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files\pyprobe\python.exe" -c "import asyncio;asyncio.run(asyncio.sleep(0.1))" && echo PROBE-OK
