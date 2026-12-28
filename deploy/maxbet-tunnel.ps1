# Drži MaxBet tunel do servera sa Windows računara (umesto posebnog uređaja), pa MaxBet zahtevi sa servera izlaze sa kućne veze.
# Pokreće ga zadatak „OddsWatcher MaxBet tunel“ (pri paljenju računara, vidi install-maxbet-tunnel.ps1); posle prekida ponovo za 30 s.
param(
    [string]$Server = "2.29.154.210",
    [string]$Key = (Join-Path $HOME ".ssh\maxbet-tunnel"),
    [string]$LogDir = (Join-Path $env:LOCALAPPDATA "OddsWatcher"),
    # Prazno: ssh koristi svoj known_hosts i prvi put sam prihvata otisak servera.
    [string]$KnownHosts = ""
)

New-Item -ItemType Directory -Force $LogDir | Out-Null
$log = Join-Path $LogDir "maxbet-tunnel.log"
$hosts = if ($KnownHosts) { @("-o", "UserKnownHostsFile=$KnownHosts", "-o", "StrictHostKeyChecking=yes") } else { @("-o", "StrictHostKeyChecking=accept-new") }
# Windows OpenSSH: ssh iz Git Bash-a Avast presreće i podmeće svoj sertifikat.
$ssh = Join-Path $env:WINDIR "System32\OpenSSH\ssh.exe"

while ($true) {
    Add-Content $log "$(Get-Date -Format 'dd.MM.yyyy HH:mm:ss')  povezujem se na $Server"
    & $ssh -i $Key -N -o BatchMode=yes -o ExitOnForwardFailure=yes -o ServerAliveInterval=30 -o ServerAliveCountMax=3 @hosts `
        -R 172.17.0.1:1080 "tunnel@$Server" 2>&1 | Add-Content $log
    Add-Content $log "$(Get-Date -Format 'dd.MM.yyyy HH:mm:ss')  veza prekinuta (kod $LASTEXITCODE), ponovo za 30 s"
    # Dnevnik ne raste unedogled
    if ((Get-Item $log).Length -gt 1MB) { Get-Content $log -Tail 500 | Set-Content $log -Encoding utf8 }
    Start-Sleep -Seconds 30
}
