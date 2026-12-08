#!/usr/bin/env bash
# Detekcija uređaja paketomata (POS terminal, barkod skener, kontroler) za tehničara; ide uz program u svakom izdanju:
#   sudo systemctl stop toppos-kiosk
#   sudo /opt/toppos-kiosk/current/detect.sh [--write] [--json] [--serial <port>]... [--range <opseg>]... [--tcp-port <n>]
#     [--controller-type <Serial|SerialDailyExpress|NCU16L|NCU24L>]
#   sudo systemctl start toppos-kiosk
# Probe samo čitaju stanje (nikad ne otvaraju vrata). Izveštaj ide na ekran, log u /var/log/toppos-kiosk/detekcija-*.log.
# --write: uređaje nađene tačno jednom upisuje u /etc/toppos-kiosk/app-configuration.json (pre toga kopija .bak).
# --controller-type: model koji je izabrao operater; proba se samo on, a Locker.ControllerType se ne upisuje.
# Kiosk mora biti zaustavljen: drži serijske portove i jedinu vezu sa mrežnim kontrolerom (program to proverava i sam).
# Izlaz: 0 svi uređaji nađeni, 1 neki nije nađen ili je nađen više puta, 2 detekcija ili upis nije izvršen.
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

write=0
json=0
custom_config=0
controller_type=
args=()
previous=
for arg in "$@"; do
	case "$arg" in
		--write) write=1 ;;
		*)
			[ "$arg" = "--json" ] && json=1
			[ "$arg" = "--config" ] && custom_config=1
			[ "$previous" = "--controller-type" ] && controller_type=$arg
			args+=("$arg")
			;;
	esac
	previous=$arg
done

# Detekcija kao korisnik servisa (toppos: dialout za serijske portove, čita konfiguraciju, vlasnik foldera logova), ne kao
# root: log detekcije i ECR log nastaju sa istim vlasnikom kao kiosk-ovi. Folderi isti kao u servisu (toppos-kiosk.service).
detect() {
	runuser -u toppos -- env CONFIGURATION_DIRECTORY=/etc/toppos-kiosk STATE_DIRECTORY=/var/lib/toppos-kiosk \
		LOGS_DIRECTORY=/var/log/toppos-kiosk "$dir/TopPos.Kiosk" --detect "$@"
}

if [ "$write" -eq 0 ]; then
	detect ${args[@]+"${args[@]}"}
	exit $?
fi

# --write: konfiguracija pripada root-u (root:toppos 640), pa upis radi root iz JSON izveštaja detekcije (u fajlu koji
# pripada root-u); toppos ne dobija pravo upisa, a root ne piše u foldere korisnika toppos. Cilj upisa je uvek konfiguracija
# servisa; izveštaj (piše ga proces korisnika toppos) ga ne određuje.
config=/etc/toppos-kiosk/app-configuration.json
if [ "$custom_config" -eq 1 ]; then
	echo "--write menja samo $config; bez --config." >&2
	exit 2
fi
report=$(mktemp)
trap 'rm -f "$report"' EXIT
code=0
detect --json ${args[@]+"${args[@]}"} > "$report" || code=$?
if [ ! -s "$report" ]; then
	echo "Detekcija nije izvršena (izlaz $code); konfiguracija nije menjana." >&2
	exit "$code"
fi
# Ista brava kao install.sh i Agent (snimak, vraćanje, instalacija): konfiguracija se ne menja usred njihovog posla, niti
# oni usred upisa.
lock=/opt/toppos-kiosk/.install.lock
old_umask=$(umask)
umask 077
exec 9>> "$lock"
umask "$old_umask"
if ! flock -w 120 9; then
	echo "Konfiguracija nije menjana: brava $lock je zauzeta (instalacija ili Agent)." >&2
	exit 2
fi
apply_args=(--detect-apply "$report" --config "$config")
[ "$json" -eq 1 ] && apply_args+=(--json)
# Izabran model i koraku upisa: izveštaj piše korisnik toppos, a od modela zavisi da li se Locker.ControllerType menja.
[ -n "$controller_type" ] && apply_args+=(--controller-type "$controller_type")
"$dir/TopPos.Kiosk" "${apply_args[@]}"