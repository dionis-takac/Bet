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

Za javnu stranu popuni i:
- `SITE_HOST`: domen koji pokazuje na server. Bez svog domena može IP sa crticama, npr. `1-2-3-4.sslip.io`.
- `SITE_USER`: korisničko ime za prijavu.
- `SITE_HASH`: heš lozinke u **jednostrukim navodnicima**. Pravi ga `docker run --rm -it caddy:2 caddy hash-password`.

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

Strana je na `https://SITE_HOST`. Aplikacija sama nema prijavu, pa HTTPS i lozinku dodaje Caddy (`deploy/Caddyfile`).
U Hetzner firewall-u treba da budu otvoreni samo TCP portovi 22, 80 i 443. Port 5052 ne otvaraj.

Nova lozinka: napravi heš kao u koraku 3, upiši ga u `.env`, pa `docker compose up -d caddy`.

Bez javne strane može i kroz SSH tunel. **Laptop:** `ssh -L 8052:localhost:5052 root@IP`, pa http://localhost:8052.

## Nova verzija

Ponovi korak 2, pa na **serveru**: `cd /opt/oddswatcher && rm -rf src && tar -xzf oddswatcher.tar.gz && docker compose up -d --build`. `.env` i baza ostaju.
`rm -rf src` briše stari kod, jer `tar` ne briše fajlove kojih u novoj verziji više nema, pa bi pravljenje palo. Kad pravljenje padne, stara verzija radi dalje.

## MaxBet preko kućne veze

Cloudflare odbija MaxBet zahteve sa servera (adresa iz data centra), a sa kućne veze ih pušta. Zato uređaj kod kuće (Raspberry Pi, mini PC) drži SSH tunel do servera, a aplikacija šalje samo MaxBet zahteve kroz njega. Ostalo ide direktno sa servera.
Ključ uređaja sme samo da otvori taj tunel, na `172.17.0.1:1080`; ta adresa postoji samo na serveru, za Docker.

**Laptop** (ključ za uređaj, jednom):
```powershell
ssh-keygen -t ed25519 -N '""' -C maxbet-tunnel -f $HOME\.ssh\maxbet-tunnel
scp $HOME\.ssh\maxbet-tunnel.pub root@IP:/opt/oddswatcher/
```
**Server** (jednom): `cd /opt/oddswatcher && bash deploy/tunnel-server.sh maxbet-tunnel.pub`

**Uređaj** (Linux sa systemd-om; ključ i servis prebaci sa laptopa, npr. `scp $HOME\.ssh\maxbet-tunnel deploy\maxbet-tunnel.service pi@UREDJAJ:`):
```bash
sudo install -d -m 700 /etc/oddswatcher
sudo install -m 600 maxbet-tunnel /etc/oddswatcher/
sed -i 's/tunnel@IP/tunnel@ADRESA_SERVERA/' maxbet-tunnel.service
sudo install -m 644 maxbet-tunnel.service /etc/systemd/system/
sudo systemctl daemon-reload && sudo systemctl enable --now maxbet-tunnel
systemctl status maxbet-tunnel --no-pager
```
**Server**: u `.env` upiši `MAXBET_ENABLED=true` i `MAXBET_PROXY=socks5://host.docker.internal:1080`, pa `docker compose up -d`.
Na „Mečevima“, u tehničkim detaljima, red „MaxBet“ treba da pokaže broj mečeva i „preko socks5://…“. Kad je uređaj ugašen, tamo piše greška, MaxBet se pokušava na 5 min, a Mozzart radi normalno.
**Bez posebnog uređaja (Windows računar):** tunel drži `deploy/maxbet-tunnel.ps1`. Pokreće ga zadatak „OddsWatcher MaxBet tunel“ pri prijavi, a posle prekida (san, pad interneta) se sam ponovo povezuje za 30 s. MaxBet tada radi samo dok je računar upaljen i budan. Zadatak se pravi jednom, u PowerShell-u:
```powershell
$a = New-ScheduledTaskAction -Execute powershell.exe -Argument '-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File C:\Projects\Bet\deploy\maxbet-tunnel.ps1'
$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit 0 -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName 'OddsWatcher MaxBet tunel' -Action $a -Trigger (New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME) -Settings $s
Start-ScheduledTask 'OddsWatcher MaxBet tunel'
```
Dnevnik je u `%LOCALAPPDATA%\OddsWatcher\maxbet-tunnel.log`, a uklanja se sa `Unregister-ScheduledTask 'OddsWatcher MaxBet tunel'`.
Mora Windows OpenSSH (`C:\Windows\System32\OpenSSH\ssh.exe`, to skripta i koristi): ssh iz Git Bash-a Avast presreće i podmeće svoj sertifikat, pa ga aplikacija odbija.

## Kopija baze

`deploy/backup.sh` pravi i proverava kopiju i čuva poslednjih 7 u `/var/backups/oddswatcher`. Svake noći u 4:00 pokreće ga systemd.

**Server** (podešava se jednom):
```bash
cat > /etc/systemd/system/oddswatcher-backup.service <<'U'
[Unit]
Description=Kopija OddsWatcher baze
Requires=docker.service
After=docker.service
[Service]
Type=oneshot
ExecStart=/bin/bash /opt/oddswatcher/deploy/backup.sh
U
cat > /etc/systemd/system/oddswatcher-backup.timer <<'U'
[Unit]
Description=Kopija OddsWatcher baze svake noci
[Timer]
OnCalendar=*-*-* 04:00:00 Europe/Belgrade
Persistent=true
[Install]
WantedBy=timers.target
U
systemctl daemon-reload && systemctl enable --now oddswatcher-backup.timer
systemctl start oddswatcher-backup.service && ls -lh /var/backups/oddswatcher
```
Kopije su na istom serveru, pa ih povremeno prebaci. **Laptop:** `scp -r root@IP:/var/backups/oddswatcher .`

Vraćanje (zamenjuje postojeću bazu), **server**:
```bash
cd /opt/oddswatcher && gunzip -c /var/backups/oddswatcher/IME.bak.gz > vracanje.bak
bash deploy/restore.sh vracanje.bak && docker compose up -d
```
