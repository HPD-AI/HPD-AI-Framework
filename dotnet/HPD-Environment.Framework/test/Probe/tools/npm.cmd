@echo off
set D=%TEMP%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
set "PATH=C:\Program Files\probenode;%PATH%" && call "C:\Program Files\probenode\npm.cmd" install is-odd --no-audit --no-fund && echo PROBE-OK
