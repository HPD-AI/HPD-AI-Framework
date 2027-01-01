$there = 'http://10.0.2.2:8000'; $p = $env:ProgramFiles; $env:PATH = "$p\probenode;$p\pyprobe;$p\Git\cmd;$p\dotnet;$env:PATH"; $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$file = "$env:TEMP\out.txt"
"administrator: $(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole('Administrators'))" | Out-File -Encoding utf8 $file
& $p\dotnet\dotnet.exe vstest "$p\tests\HPD-Environment.HostProcess.Tests.dll" --logger:"console;verbosity=normal" --ResultsDirectory:$env:TEMP 2>&1 | ForEach-Object { "$_" } | Out-File -Append -Encoding utf8 $file
curl.exe -s --data-binary "@$file" "$there/say" | Out-Null
if ((Get-Content $file -Raw) -match 'Passed \S*InAContainer_DeveloperToolsWork') { Set-Content C:\Users\Public\works yes }
