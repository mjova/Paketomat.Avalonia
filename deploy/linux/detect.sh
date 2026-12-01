#!/usr/bin/env bash
# Detekcija uređaja paketomata (POS terminal, barkod skener, kontroler) za tehničara; ide uz program u svakom izdanju:
#   sudo systemctl stop toppos-kiosk
#   sudo /opt/toppos-kiosk/current/detect.sh [--json] [--serial <port>]...
#   sudo systemctl start toppos-kiosk
# Probe samo čitaju stanje (nikad ne otvaraju vrata). Izveštaj ide na ekran, log u /var/log/toppos-kiosk/detekcija-*.log.
# Kiosk mora biti zaustavljen: drži serijske portove i jedinu vezu sa mrežnim kontrolerom (program to proverava i sam).
# Izlaz: 0 svi uređaji nađeni, 1 neki nije nađen ili je nađen više puta, 2 detekcija nije izvršena.
set -euo pipefail

if [ "$(id -u)" -ne 0 ]; then
	echo "Pokrenuti kao root (sudo)." >&2
	exit 2
fi
if systemctl is-active --quiet toppos-kiosk 2>/dev/null; then
	echo "Kiosk radi i drži uređaje. Prvo: sudo systemctl stop toppos-kiosk" >&2
	exit 2
fi

dir=$(dirname "$(readlink -f "$0")")
# Folder logova pravi systemd tek pri prvom startu servisa (LogsDirectory=); detekcija posle instalacije, pre prvog starta
# kiosk-a, pravi ga kao i systemd (vlasnik toppos, 755).
[ -d /var/log/toppos-kiosk ] || install -d -m 755 -o toppos -g toppos /var/log/toppos-kiosk
# Kao korisnik servisa (toppos: dialout za serijske portove, čita konfiguraciju, vlasnik foldera logova), ne kao root: log
# detekcije i ECR log nastaju sa istim vlasnikom kao kiosk-ovi. Folderi isti kao u servisu (toppos-kiosk.service).
exec runuser -u toppos -- env CONFIGURATION_DIRECTORY=/etc/toppos-kiosk STATE_DIRECTORY=/var/lib/toppos-kiosk \
	LOGS_DIRECTORY=/var/log/toppos-kiosk "$dir/TopPos.Kiosk" --detect "$@"
