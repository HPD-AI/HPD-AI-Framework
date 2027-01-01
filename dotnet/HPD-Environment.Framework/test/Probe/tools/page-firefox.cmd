@echo off
set D=%TEMP%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
md p && copy "C:\Program Files\probe\fox.txt" p\user.js && "C:\Program Files\Mozilla Firefox\firefox.exe" --headless --no-remote --profile "%CD%\p" --screenshot "%CD%\s.png" https://example.com/ & dir s.png && echo PROBE-OK
