@echo off
set D=%LOCALAPPDATA%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
echo {"scripts":{"t":"node -e console.log(1)"}}> package.json && set "PATH=C:\Program Files\nodejs;%PATH%" && call "C:\Program Files\nodejs\npm.cmd" run t && echo PROBE-OK
