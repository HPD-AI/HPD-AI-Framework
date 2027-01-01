@echo off
set D=%TEMP%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files\probe\probe.exe" escape && echo PROBE-OK
