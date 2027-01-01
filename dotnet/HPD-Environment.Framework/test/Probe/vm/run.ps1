$there = 'http://10.0.2.2:8000'
function Say($text) { $text | Out-File -Encoding utf8 "$env:TEMP\say.txt"; curl.exe -s --retry 5 --retry-connrefused --data-binary "@$env:TEMP\say.txt" "$there/say" | Out-Null }
try {
  $v = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
  Say "Windows $($v.DisplayVersion) $($v.CurrentBuild).$($v.UBR) $($v.EditionID) $env:PROCESSOR_ARCHITECTURE, started"
  if (-not (Test-Path C:\payload.done)) {
    curl.exe -s --retry 5 -o C:\payload.tgz "$there/payload.tgz"
    tar.exe -xzf C:\payload.tgz -C "$env:ProgramFiles"; Say "unpacked: $(Get-ChildItem $env:ProgramFiles -Name)"
    Set-Content "$env:USERPROFILE\probe-secret.txt" secret; Set-Content C:\payload.done yes
  }
  Remove-Item C:\Users\Public\tests.txt -ErrorAction SilentlyContinue
  Start-ScheduledTask tests; Start-Sleep 5
  while ((Get-ScheduledTask tests).State -eq 'Running') { Start-Sleep 3 }
  if (Test-Path C:\Users\Public\works) { Say 'finished'; curl.exe -s -X POST "$there/done"; return }

  $round = 1 + [int](Get-Content C:\round -ErrorAction SilentlyContinue); Set-Content C:\round $round
  if ($round -gt 3) { Say 'no folders by name only, also with the updates'; curl.exe -s -X POST "$there/done"; return }
  Say "this Windows does not have all of it yet: looking for updates, round $round"
  $session = New-Object -ComObject Microsoft.Update.Session
  $found = $session.CreateUpdateSearcher().Search("IsInstalled=0 and Type='Software' and IsHidden=0").Updates
  $wanted = New-Object -ComObject Microsoft.Update.UpdateColl
  foreach ($u in $found) { Say "offered: $($u.Title)"; if ($u.Title -notmatch 'Defender|Malicious|Antivirus') { if (-not $u.EulaAccepted) { $u.AcceptEula() }; [void]$wanted.Add($u) } }
  if ($wanted.Count -eq 0) { Say 'no updates offered'; Start-Sleep 60; Restart-Computer -Force; return }
  $d = $session.CreateUpdateDownloader(); $d.Updates = $wanted; $r = $d.Download(); Say "downloaded: $($r.ResultCode) $($r.HResult)"
  $i = $session.CreateUpdateInstaller(); $i.Updates = $wanted; $r = $i.Install(); Say "installed: $($r.ResultCode) $($r.HResult), restart $($r.RebootRequired)"
  Restart-Computer -Force
} catch { Say "ERROR $_ $($_.ScriptStackTrace)"; curl.exe -s -X POST "$there/done" }
