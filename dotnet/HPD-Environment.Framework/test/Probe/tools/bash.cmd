@echo off
set D=%LOCALAPPDATA%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files\Git\bin\bash.exe" -c "echo hi | cat; ls / | head -2" && echo PROBE-OK
