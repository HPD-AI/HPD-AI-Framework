@echo off
set D=%TEMP%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
C:\Windows\System32\curl.exe -sS --ssl-no-revoke -o out.txt https://example.com/ && findstr /c:"Example Domain" out.txt && echo PROBE-OK
