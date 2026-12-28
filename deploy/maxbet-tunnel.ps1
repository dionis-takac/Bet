# Drži MaxBet tunel do servera sa Windows računara (umesto posebnog uređaja), pa MaxBet zahtevi sa servera izlaze sa kućne veze.
# Pokreće ga zadatak „OddsWatcher MaxBet tunel“ pri prijavi; posle prekida (san, pad interneta) ponovo za 30 s.
# Dnevnik prekida: %LOCALAPPDATA%\OddsWatcher\maxbet-tunnel.log
param([string]$Server = "2.29.154.210")

$key = Join-Path $HOME ".ssh\maxbet-tunnel"
$dir = Join-Path $env:LOCALAPPDATA "OddsWatcher"
New-Item -ItemType Directory -Force $dir | Out-Null
$log = Join-Path $dir "maxbet-tunnel.log"

while ($true) {
    Add-Content $log "$(Get-Date -Format 'dd.MM.yyyy HH:mm:ss')  povezujem se na $Server"
    & ssh.exe -i $key -N -o BatchMode=yes -o ExitOnForwardFailure=yes -o ServerAliveInterval=30 -o ServerAliveCountMax=3 `
        -o StrictHostKeyChecking=accept-new -R 172.17.0.1:1080 "tunnel@$Server" 2>&1 | Add-Content $log
    Add-Content $log "$(Get-Date -Format 'dd.MM.yyyy HH:mm:ss')  veza prekinuta (kod $LASTEXITCODE), ponovo za 30 s"
    # Dnevnik ne raste unedogled
    if ((Get-Item $log).Length -gt 1MB) { Get-Content $log -Tail 500 | Set-Content $log -Encoding utf8 }
    Start-Sleep -Seconds 30
}
