$there = 'http://10.0.2.2:8000'; $env:PATH = "$env:ProgramFiles\probenode;$env:ProgramFiles\Git\cmd;$env:PATH"; $env:QUIET = '1'
$probe = "$env:ProgramFiles\probe\probe.exe"; $node = "$env:ProgramFiles\probenode\node.exe"; $file = "$env:TEMP\out.txt"
function Try-It($name, [scriptblock]$what) {
  "#### $name" | Out-File -Encoding utf8 $file; & $what 2>&1 | ForEach-Object { "$_" } | Out-File -Append -Encoding utf8 $file
  curl.exe -s --data-binary "@$file" "$there/say" | Out-Null; Get-Content $file -Raw
}
New-Item -ItemType Directory -Force C:\probe-work | Out-Null
$said = Try-It 'info' { "administrator: $(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole('Administrators'))"; & $probe info }
if ($said -notmatch 'start 1: \d+ ms, 0, hi') { return }
$all = $said -match '"BaseContainerSupportsEnumeratePaths":true'; $mode = if ($all) { 'parents' } else { 'drive' }
[void](Try-It 'tools' { & $node "$env:ProgramFiles\probe\drive.mjs" tools $mode })
[void](Try-It 'ways out' { & $probe escapes })
[void](Try-It 'browsers' { & $node "$env:ProgramFiles\probe\drive.mjs" browsers $mode shell,edge })
$ps = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
foreach ($n in 'first', 'second') { [void](Try-It "powershell $n" { & $node "$env:ProgramFiles\probe\refused.mjs" "ps$n" $ps -NoProfile -NonInteractive -Command "cmd /c echo hi | Select-String hi" }) }
if ($all) { Set-Content C:\Users\Public\works yes }
