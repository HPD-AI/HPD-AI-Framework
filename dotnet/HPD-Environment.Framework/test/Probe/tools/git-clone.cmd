@echo off
set D=%LOCALAPPDATA%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files\Git\cmd\git.exe" clone -q --depth 1 https://github.com/octocat/Hello-World.git h && echo PROBE-OK
