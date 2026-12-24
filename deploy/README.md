# Postavljanje na Linux server (npr. Hetzner CX23)

Potreban je x86 server sa Ubuntu 24.04 i 4 GB memorije. SQL Server ne radi na ARM-u (CAX).
Umesto `IP` svuda upiši adresu servera. Komande su označene mestom gde se pokreću.

## 1. Docker

**Server** (`ssh root@IP`):
```bash
apt update && apt -y upgrade
curl -fsSL https://get.docker.com | sh
mkdir -p /opt/oddswatcher
```

## 2. Kod

**Laptop**, u folderu projekta (šalje samo komitovane fajlove; isto važi i za svaku novu verziju):
```powershell
git archive -o $env:TEMP\oddswatcher.tar.gz HEAD
scp $env:TEMP\oddswatcher.tar.gz root@IP:/opt/oddswatcher/
```

## 3. Ključevi

**Server:**
```bash
cd /opt/oddswatcher && tar -xzf oddswatcher.tar.gz
cp .env.example .env && chmod 600 .env
nano .env
```
Lozinku za bazu smisli novu (bar 12 znakova: velika i mala slova i brojevi, bez `$`, `;` i navodnika).
Svoje ključeve vidiš na laptopu sa `dotnet user-secrets list --project src\OddsWatcher`.
Lozinka važi od prvog pokretanja baze; kasnija izmena u `.env` je ne menja u bazi.

## 4. Prenos baze

Prvo **ugasi aplikaciju na laptopu**: dve aplikacije šalju duple poruke i dvostruko troše PulseScore pozive.

**Laptop:**
```powershell
sqlcmd -S .\SQLEXPRESS -E -C -Q "BACKUP DATABASE OddsWatcher TO DISK=N'C:\Users\Public\OddsWatcher.bak' WITH COPY_ONLY, INIT, CHECKSUM"
scp C:\Users\Public\OddsWatcher.bak root@IP:/opt/oddswatcher/
```
**Server:**
```bash
cd /opt/oddswatcher && bash deploy/restore.sh OddsWatcher.bak
```
Bez ovog koraka aplikacija pravi praznu bazu, pa podešavanja i Telegram Chat ID upisuješ ponovo.

## 5. Pokretanje

**Server:**
```bash
docker compose up -d --build
docker compose ps
docker compose logs -f app     # izlaz: Ctrl+C
curl -s -o /dev/null -w "%{http_code}\n" "https://prod-public-api.livescore.com/v1/api/app/date/soccer/$(date +%Y%m%d)/0?MD=1"
```
Poslednja komanda proverava da li LiveScore prihvata server: treba da ispiše `200`. Ako ne, alarmi rade, ali „Statistika“ nema rezultate.
Aplikacija i baza se posle restarta servera pokreću same.

## 6. Otvaranje strane

Aplikacija nema prijavu, zato je dostupna samo sa samog servera. **Laptop:**
```powershell
ssh -L 8052:localhost:5052 root@IP
```
Dok je taj prozor otvoren, strana je na http://localhost:8052. U Hetzner firewall-u treba da bude otvoren samo port 22.

## Nova verzija

Ponovi korak 2, pa na **serveru**: `cd /opt/oddswatcher && tar -xzf oddswatcher.tar.gz && docker compose up -d --build`. `.env` i baza ostaju.

## Kopija baze

**Server:**
```bash
docker compose exec db bash -c '/opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -Q "BACKUP DATABASE OddsWatcher TO DISK=N'\''/var/opt/mssql/data/kopija.bak'\'' WITH INIT"'
docker compose cp db:/var/opt/mssql/data/kopija.bak .
```
