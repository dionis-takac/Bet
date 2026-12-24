#!/usr/bin/env bash
# Noćna kopija baze: pravi je, proverava i čuva poslednjih 7 u /var/backups/oddswatcher.
# Pokreće je systemd tajmer oddswatcher-backup.timer.
set -euo pipefail
umask 077
cd /opt/oddswatcher
dir=/var/backups/oddswatcher
mkdir -p "$dir"
out="$dir/OddsWatcher-$(date +%Y%m%d-%H%M%S).bak"
trap 'rm -f "$out"' ERR

docker compose exec -T db bash -c '/opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -b -Q "
BACKUP DATABASE OddsWatcher TO DISK = N'\''/var/opt/mssql/data/nocna.bak'\'' WITH COPY_ONLY, INIT, FORMAT, CHECKSUM;
RESTORE VERIFYONLY FROM DISK = N'\''/var/opt/mssql/data/nocna.bak'\'' WITH CHECKSUM"' </dev/null
docker compose cp db:/var/opt/mssql/data/nocna.bak "$out"
gzip "$out"
gzip -t "$out.gz"

# Stare se brišu tek kad je nova ispravna.
ls -1t "$dir"/OddsWatcher-*.bak.gz | tail -n +8 | xargs -r rm --
echo "Kopija: $out.gz"
