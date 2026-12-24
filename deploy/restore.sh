#!/usr/bin/env bash
# Vraća OddsWatcher.bak sa laptopa u bazu na serveru. Postojeća baza na serveru se zamenjuje.
# Upotreba: bash deploy/restore.sh OddsWatcher.bak
set -euo pipefail
bak=${1:?navedi .bak fajl}
[ -f "$bak" ] || { echo "Nema fajla $bak"; exit 1; }

docker compose stop app 2>/dev/null || true
docker compose up -d --wait db
docker compose cp "$bak" db:/var/opt/mssql/data/prenos.bak
docker compose exec -T -u root db chown mssql /var/opt/mssql/data/prenos.bak
docker compose exec -T db bash -c '/opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -b -Q "
RESTORE DATABASE OddsWatcher FROM DISK = N'\''/var/opt/mssql/data/prenos.bak'\'' WITH REPLACE,
  MOVE N'\''OddsWatcher'\'' TO N'\''/var/opt/mssql/data/OddsWatcher.mdf'\'',
  MOVE N'\''OddsWatcher_log'\'' TO N'\''/var/opt/mssql/data/OddsWatcher_log.ldf'\''"'
docker compose exec -T -u root db rm /var/opt/mssql/data/prenos.bak
echo "Baza je preneta. Pokreni: docker compose up -d --build"
