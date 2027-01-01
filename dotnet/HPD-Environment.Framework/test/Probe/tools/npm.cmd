@echo off
set D=%LOCALAPPDATA%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
set "PATH=C:\Program Files\nodejs;%PATH%" && call "C:\Program Files\nodejs\npm.cmd" install is-odd --no-audit --no-fund && echo PROBE-OK
