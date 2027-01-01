@echo off
set D=%TEMP%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
echo {"scripts":{"t":"node -e console.log(1)"}}> package.json && set "PATH=C:\Program Files\probenode;%PATH%" && call "C:\Program Files\probenode\npm.cmd" run t && echo PROBE-OK
