@echo off
set D=%LOCALAPPDATA%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files\nodejs\node.exe" "C:\Program Files\probe\fork.js" && echo PROBE-OK
