@echo off
set D=%LOCALAPPDATA%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files\nodejs\node.exe" -e "console.log(require('child_process').execFileSync('cmd.exe',['/c','echo hi'],{encoding:'utf8'}))" && echo PROBE-OK
