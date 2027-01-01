# Once, at the first logon: the rest runs at each logon, as Windows may have to restart for its updates.
Copy-Item "$PSScriptRoot\run.ps1", "$PSScriptRoot\tests.ps1" C:\
powercfg /change standby-timeout-ac 0; powercfg /change monitor-timeout-ac 0
$p = New-ScheduledTaskPrincipal -UserId runneradmin -LogonType Interactive -RunLevel Highest
$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Hours 4)
$a = New-ScheduledTaskAction -Execute powershell.exe -Argument '-NoProfile -ExecutionPolicy Bypass -File C:\run.ps1'
Register-ScheduledTask -TaskName run -Action $a -Principal $p -Settings $s -Trigger (New-ScheduledTaskTrigger -AtLogOn -User runneradmin) | Out-Null
# The tests themselves have no rights of an administrator.
$p = New-ScheduledTaskPrincipal -UserId runneradmin -LogonType Interactive -RunLevel Limited
$a = New-ScheduledTaskAction -Execute powershell.exe -Argument '-NoProfile -ExecutionPolicy Bypass -File C:\tests.ps1'
Register-ScheduledTask -TaskName tests -Action $a -Principal $p -Settings $s | Out-Null
Start-ScheduledTask run
