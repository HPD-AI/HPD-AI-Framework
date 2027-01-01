@echo off
set D=%TEMP%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files\probe\HPD-Environment.HostProcess.Tests.exe" escape && echo PROBE-OK
