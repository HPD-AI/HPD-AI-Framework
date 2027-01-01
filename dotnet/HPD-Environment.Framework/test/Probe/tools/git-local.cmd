@echo off
set D=%LOCALAPPDATA%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files\Git\cmd\git.exe" init -q . && echo a> f.txt && "C:\Program Files\Git\cmd\git.exe" add f.txt && "C:\Program Files\Git\cmd\git.exe" -c user.name=p -c user.email=p@example.com commit -qm x && "C:\Program Files\Git\cmd\git.exe" log --oneline && echo PROBE-OK
