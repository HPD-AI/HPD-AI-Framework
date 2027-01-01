# The coding tools and the environment in Linux containers on this Windows machine, with the engine that runs here, such as Docker Desktop.
# It changes nothing outside this checkout but the engine's images, and writes what came out to hpd-result.txt in the checkout's folder.
#   powershell -ExecutionPolicy Bypass -File windows-containers.ps1 [-Engine <pipe>] [-ToolsImage <image that is there already>]
param([string] $Engine = '\\.\pipe\dockerDesktopLinuxEngine', [string] $ToolsImage = '')

# What a program says on its standard error is not a fault by itself.
$ErrorActionPreference = 'Continue'
$tests = Split-Path $PSScriptRoot
$root = (Resolve-Path "$PSScriptRoot\..\..\..\..\..").Path
$result = Join-Path $root 'hpd-result.txt'
$work = Join-Path $root '.hpd-work'
New-Item -ItemType Directory -Force $work | Out-Null
Set-Content $result "Started $(Get-Date -Format s)" -Encoding UTF8

# The result is meant to be shown to others, so it has no names of the user or the machine.
function Say([Parameter(ValueFromPipeline)] $line) {
    process {
        $text = "$line"
        foreach ($name in $env:USERNAME, $env:COMPUTERNAME) { if ("$name".Length -gt 2) { $text = $text.Replace($name, 'me') } }
        Write-Host $text
        Add-Content $result $text -Encoding UTF8
    }
}
$builder = ''
function Stop-Here($why) { if ($builder) { docker rm -f $builder 2>&1 | Out-Null }; Say "STOPPED: $why"; exit 1 }
function Run($what, [scriptblock] $command) {
    Say "== $what"
    $began = Get-Date
    & $command 2>&1 | Say
    $code = $LASTEXITCODE
    Say "== $what ended with $code after $([int]((Get-Date) - $began).TotalSeconds) s"
    if ($code -ne 0) { Stop-Here "$what did not work." }
}

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { Stop-Here 'There is no docker command. Install Docker Desktop and start it.' }
if ([IO.Directory]::GetFiles('\\.\pipe\') -notcontains $Engine) { Stop-Here "The engine is not running: there is no $Engine. Start Docker Desktop, with Linux containers." }
$env:DOCKER_HOST = 'npipe://' + $Engine.Replace('\', '/')
$system = docker info --format '{{.OSType}} {{.Architecture}} {{.OperatingSystem}} {{.ServerVersion}} {{.KernelVersion}}' 2>&1
Say "Windows $([Environment]::OSVersion.Version), engine: $system"
if ("$system" -notlike 'linux *') { Stop-Here 'The engine does not run Linux containers. In the menu of Docker Desktop, choose "Switch to Linux containers".' }
$architecture = if ("$system" -match ' (aarch64|arm64) ') { 'arm64' } else { 'x64' }

# An SDK only for this checkout when the machine has none that fits.
if (-not ((Get-Command dotnet -ErrorAction SilentlyContinue) -and ((dotnet --list-sdks) -match '^11\.'))) {
    Say '== The .NET SDK 11, in the folder .hpd-work only'
    [Net.ServicePointManager]::SecurityProtocol = 'Tls12'
    Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile "$work\dotnet-install.ps1" -UseBasicParsing
    & "$work\dotnet-install.ps1" -Channel 11.0 -InstallDir "$work\dotnet" | Out-Null
    $env:DOTNET_ROOT = "$work\dotnet"
    $env:PATH = "$work\dotnet;$env:PATH"
    if (-not ((Get-Command dotnet -ErrorAction SilentlyContinue) -and ((dotnet --list-sdks) -match '^11\.'))) { Stop-Here 'The .NET SDK could not be installed.' }
}
$env:DOTNET_NOLOGO = '1'; $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

$programs = "$root\dotnet\HPD-Environment.Framework\src\HPD-Environment.Sandboxing.Programs"
if (-not (Test-Path "$programs\helpers\linux-$architecture\hpd-sandbox-helper")) {
    # They are Linux programs, so a container builds them.
    git -C $root -c core.autocrlf=false archive -o "$work\source.tar" HEAD
    $builder = "hpd-build-$([Guid]::NewGuid().ToString('N'))"
    $build = "apt-get update -qq && apt-get install -y -qq clang lld xz-utils > /dev/null && mkdir /build && tar -xf /source.tar -C /build && " +
        "cd /build/dotnet/HPD-Environment.Framework && bash eng/build-sandbox-helper.sh $architecture && tar -C src/HPD-Environment.Sandboxing.Programs -cf /helpers.tar helpers"
    Run 'What runs sandboxes in a container: image' { docker create --name $builder mcr.microsoft.com/dotnet/sdk:11.0 bash -c $build }
    Run 'What runs sandboxes in a container: source' { docker cp "$work\source.tar" "${builder}:/source.tar" }
    Run 'What runs sandboxes in a container: build' { docker start -a $builder }
    Run 'What runs sandboxes in a container: result' { docker cp "${builder}:/helpers.tar" "$work\helpers.tar" }
    Run 'What runs sandboxes in a container: removal' { docker rm -f $builder }
    $builder = ''
    Run 'What runs sandboxes in a container: unpack' { & "$env:SystemRoot\System32\tar.exe" -C $programs -xf "$work\helpers.tar" }
}

if (-not $ToolsImage) {
    $ToolsImage = 'hpd-real-tools:latest'
    Run 'An image with the tools' { docker build -t $ToolsImage -f "$PSScriptRoot\tools.Dockerfile" $work }
}
Run 'A small image' { docker pull docker.io/library/alpine:3.20 }

$env:HPD_CONTAINER_IMAGE = 'docker.io/library/alpine:3.20'
$env:HPD_CONTAINER_ENGINE_SOCKET = $Engine
$env:HPD_REAL_TOOLS_IMAGE = $ToolsImage
$env:HPD_REAL_TOOLS = 'pyright,basedpyright,ruff,pylsp,typescript,html,css,json,yaml,eslint,biome,bash-language-server,gopls,clangd,debugpy,gdb,delve,rdbg'
# The tests name the engine themselves.
$host_ = $env:DOCKER_HOST; Remove-Item Env:DOCKER_HOST

$failed = 0
function Test($what, $project, $filter) {
    Push-Location $project
    Run "Build: $what" { dotnet build -f net11.0 -v q -clp:ErrorsOnly }
    Say "== $what"
    dotnet test -f net11.0 --no-build --filter $filter --blame-hang-timeout 5m --logger 'console;verbosity=normal' 2>&1 | Where-Object { "$_" -notmatch '^\[xUnit' } | Say
    if ($LASTEXITCODE -ne 0) { $script:failed++ }
    Pop-Location
}
Test 'Language servers and debuggers in a container' $tests '(FullyQualifiedName~RealLanguageServerTests.A|FullyQualifiedName~RealDebuggerTests.A)&DisplayName~container'
# After them: a lot of data at once makes Podman stop answering on Windows, also with its own command line, and some of these send that.
Test 'The environment' "$root\dotnet\HPD-Environment.Framework\test\HPD-Environment.Containers.Docker.Tests" 'FullyQualifiedName~DockerEnvironmentTests|FullyQualifiedName~EngineSocketTests'

$env:DOCKER_HOST = $host_
# An engine that hangs does not answer this either.
$question = Start-Process docker -ArgumentList 'ps -aq --filter label=io.hpd.provider=hpd.execution.docker-containers' -PassThru -NoNewWindow -RedirectStandardOutput "$work\left.txt"
$null = $question.Handle # without it there is no exit code
if (-not $question.WaitForExit(60000)) { $question.Kill(); Say 'The engine no longer answers.'; $failed++ }
elseif ($question.ExitCode) { Say 'The engine did not say which containers are left.'; $failed++ }
elseif ($left = Get-Content "$work\left.txt") { Say "Containers left behind: $left"; $failed++ }
Say "DONE: $(if ($failed) { "$failed part(s) with failures" } else { 'everything passed' }). Please send the file $result"
exit $failed
