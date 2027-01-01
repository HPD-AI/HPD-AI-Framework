@echo off
set D=%TEMP%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe" --headless=new --disable-gpu --no-sandbox --no-first-run --user-data-dir="%CD%\p" --proxy-server=http://127.0.0.1:60080 --dump-dom https://example.com/ > out.txt 2>err.txt & findstr /c:"Example Domain" out.txt || (powershell -NoProfile -Command "Get-Content err.txt -Tail 4" & cmd /c exit 1) && echo PROBE-OK
