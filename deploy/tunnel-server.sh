#!/usr/bin/env bash
# Jednom na serveru: korisnik "tunnel" čiji ključ sme samo da otvori SOCKS tunel na 172.17.0.1:1080, za MaxBet kroz kućnu vezu.
# Ta adresa postoji samo na serveru (Docker), pa tunel nije vidljiv spolja. Ponovno pokretanje sa novim ključem menja stari.
# Upotreba: bash deploy/tunnel-server.sh maxbet-tunnel.pub
set -euo pipefail
pub=${1:?navedi javni ključ uređaja (.pub)}
[ -f "$pub" ] || { echo "Nema fajla $pub"; exit 1; }

id tunnel >/dev/null 2>&1 || useradd --system --create-home --shell /usr/sbin/nologin tunnel
usermod -p '*' tunnel # bez lozinke, ali nalog nije zaključan (inače ssh ne pušta ni ključ)
install -d -m 700 -o tunnel -g tunnel /home/tunnel/.ssh
echo "restrict,port-forwarding,permitlisten=\"172.17.0.1:1080\",command=\"/usr/sbin/nologin\" $(cat "$pub")" > /home/tunnel/.ssh/authorized_keys
chown tunnel:tunnel /home/tunnel/.ssh/authorized_keys
chmod 600 /home/tunnel/.ssh/authorized_keys

cat > /etc/ssh/sshd_config.d/50-oddswatcher-tunnel.conf <<'C'
# Tunel sluša na adresi koju uređaj navede (172.17.0.1); šta sme, ograničava authorized_keys korisnika tunnel.
GatewayPorts clientspecified
# Prekinuta veza se otkriva za ~90 s, da port 1080 bude slobodan kad se uređaj ponovo poveže.
ClientAliveInterval 30
ClientAliveCountMax 3
C
sshd -t
systemctl reload ssh
echo "Korisnik tunnel je spreman."
