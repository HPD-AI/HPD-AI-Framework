@echo off
set D=%TEMP%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files\probenode\node.exe" "C:\Program Files\probe\start.js" && echo PROBE-OK
