@echo off
set D=%TEMP%\w%RANDOM%%RANDOM%
md "%D%" && cd /d "%D%"
copy "C:\Program Files\probe\app.txt" app.csproj && set "DOTNET_CLI_HOME=%CD%" && set "NUGET_PACKAGES=%CD%\p" && "C:\Program Files\dotnet\dotnet.exe" restore -v m --nologo && echo PROBE-OK
