[CmdletBinding()]
param(
    [ValidateSet('Check','Sync','Build','Connect')]
    [string]$Action = 'Check',
    [switch]$StartApps,
    [ValidateRange(1,65535)][int]$Port = 47477
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$root = Split-Path -Parent $PSScriptRoot
$keys = Join-Path $env:LOCALAPPDATA 'IPControl-Dev\SSH'
$identity = Join-Path $keys 'ipcontrol_mac_ed25519'
$known = Join-Path $keys 'known_hosts'
if ($StartApps -and $Action -ne 'Connect') { throw 'Use -StartApps only with -Action Connect.' }
if (!(Test-Path -LiteralPath $identity) -or !(Test-Path -LiteralPath $known)) {
    throw 'Missing local IPControl SSH identity or pinned host file.'
}

function Invoke-Git {
    & git -C $root @args
    if ($LASTEXITCODE) { throw "Git failed: $args" }
}

$remote = Invoke-Git config --local --get remote.mac-worktree.url
if ($remote -notmatch '^([a-zA-Z0-9_.-]+@([0-9.]+)):(/Users/[\w./ -]+/IPControl-Dev)$') {
    throw 'Set mac-worktree to user@IPv4:/Users/.../IPControl-Dev'
}
$login = $Matches[1]
$macAddress = $Matches[2]
$macRoot = $Matches[3]
$sshOptions = @('-F','none','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes',
    '-o',"UserKnownHostsFile=$known",'-o','ConnectTimeout=5','-o','IdentitiesOnly=yes',
    '-o','ForwardAgent=no','-o','ClearAllForwardings=yes','-o','UpdateHostKeys=no',
    '-o','ServerAliveInterval=10','-o','ServerAliveCountMax=3','-i',$identity)
function Invoke-Mac([string]$Command) {
    $setup = "cd '$macRoot' || exit 1; export DEVELOPER_DIR=/Library/Developer/CommandLineTools; " +
        'export PATH=/Library/Developer/CommandLineTools/usr/bin:/usr/local/bin:/opt/homebrew/bin:$PATH; '
    & ssh @sshOptions $login ($setup + $Command)
    if ($LASTEXITCODE) { throw "Mac command failed ($LASTEXITCODE)." }
}

$commit = Invoke-Git rev-parse HEAD
if ($Action -eq 'Sync') {
    if ((Invoke-Git branch --show-current) -ne 'main' -or (Invoke-Git status --porcelain)) {
        throw 'Expected a clean Windows main branch.'
    }
    Invoke-Git fetch origin refs/heads/main:refs/remotes/origin/main
    if ((Invoke-Git rev-parse refs/remotes/origin/main) -ne $commit) {
        throw 'Windows HEAD differs from NAS main. Reconcile before sending to Mac.'
    }
    $cleanMac = 'test $(git branch --show-current) = main && changes=$(git status --porcelain) && test 0 -eq ${#changes}'
    Invoke-Mac $cleanMac
    Invoke-Git push --atomic mac-worktree 'refs/remotes/origin/main:refs/remotes/origin/main'
    Invoke-Mac ($cleanMac + ' && git merge --ff-only refs/remotes/origin/main')
}

$peerCommit = Invoke-Mac 'git rev-parse HEAD'
$peerDirty = @(Invoke-Mac 'git --no-optional-locks status --porcelain').Count
$winDirty = @(Invoke-Git --no-optional-locks status --porcelain).Count
Write-Host "Windows $commit (changes: $winDirty)"
Write-Host "Mac     $peerCommit (changes: $peerDirty)"
if ($Action -eq 'Check') {
    Invoke-Mac "git --version; dotnet --version; sw_vers -productVersion; /usr/sbin/lsof -nP -iTCP:$Port -sTCP:LISTEN || true"
    Get-Process -Name IPControl.Host -ErrorAction SilentlyContinue | Select-Object Id,Path
    return
}
if ($peerCommit -ne $commit -or $winDirty -or $peerDirty) {
    throw 'Expected identical clean worktrees. Inspect changes before proceeding.'
}
if ($Action -eq 'Sync') { return }
if ($Action -eq 'Build') {
    if (Get-Process -Name IPControl.Host -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$root\Windows\*" }) {
        throw 'Exit the running Host from its tray menu before building.'
    }
    & dotnet build (Join-Path $root 'Windows\IPControl.sln') -c Debug --nologo
    if ($LASTEXITCODE) { throw 'Windows build failed.' }
    & dotnet publish (Join-Path $root 'Windows\src\IPControl.Host\IPControl.Host.csproj') -c Release -r win-x64 --self-contained true --nologo -p:DebugType=None -o (Join-Path $root 'Windows\artifacts\IPControl-win-x64')
    if ($LASTEXITCODE) { throw 'Windows publish failed.' }
    Invoke-Mac 'dotnet build macOS/IPControl.sln -c Debug --nologo'
    return
}

$apps = @(Get-Process -Name IPControl.Host -ErrorAction SilentlyContinue)
if (!$apps.Count -and $StartApps) {
    $exe = Join-Path $root 'Windows\artifacts\IPControl-win-x64\IPControl.Host.exe'
    if (!(Test-Path -LiteralPath $exe)) { throw 'Build Windows before using -StartApps.' }
    $apps = @(Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -PassThru)
    Start-Sleep -Seconds 3
}
if ($apps.Count -ne 1) { throw 'Exactly one IPControl.Host process is required.' }
$listener = Get-NetTCPConnection -LocalPort $Port -State Listen -OwningProcess $apps[0].Id -ErrorAction SilentlyContinue
if (!$listener) { throw 'Host is not listening.' }
Write-Host "Host: $($apps[0].Path)"
function Get-ActivePeers {
    [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpConnections() |
        Where-Object { $_.State -eq 'Established' -and ($_.LocalEndPoint.Port -eq $Port -or
            ($_.RemoteEndPoint.Address.ToString() -eq $macAddress -and $_.RemoteEndPoint.Port -eq $Port)) }
}
if (Get-ActivePeers) { throw 'A session already exists. Not touching it.' }
$logPath = Join-Path $env:APPDATA 'IPControl\host.log'
$offset = (Get-Item -LiteralPath $logPath).Length
$launch = if ($StartApps) { ' --start' } else { '' }
Invoke-Mac "python3 tools/mac-pair.py --port $Port$launch"
Start-Sleep -Milliseconds 900
$reader = [IO.File]::Open($logPath, 'Open', 'Read', 'ReadWrite')
try {
    $reader.Position = $offset
    $stream = [IO.StreamReader]::new($reader)
    $session = $stream.ReadToEnd()
} finally {
    $reader.Dispose()
}
$inbound = ([regex]::Matches($session, 'Connected: inbound=True')).Count
$requests = ([regex]::Matches($session,'LayoutSyncRequest received')).Count
$acks = ([regex]::Matches($session,'LayoutAck received')).Count
$ended = $session.Contains('Connection ended: inbound=True')
[pscustomobject]@{Inbound = $inbound; LayoutRequests = $requests; LayoutAcks = $acks; Disconnected = $ended}
if ($inbound -ne 1 -or $session.Contains('Connected: inbound=False') -or !$requests -or !$acks -or !$ended -or (Get-ActivePeers)) {
    throw 'Could not confirm one authenticated connection, layout round trip and clean disconnect.'
}
Write-Host 'PASS: Mac to Windows, single session, layout exchange, disconnected.'
