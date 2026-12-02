#!/bin/sh
# Glavni proces servisa toppos-kiosk: pokreće cage sa kioskom i upravlja gašenjem. Servis ima KillMode=mixed, pa SIGTERM
# (systemctl stop/restart) dobija samo ova skripta. Ona ga prosleđuje kiosku i čeka da kiosk završi (zatvaranje
# kontrolera, završni upis u status.lock); kad kiosk izađe, cage izlazi sam. Da signal ide svima odjednom, cage bi ugasio
# prikaz dok kiosk još radi. Granica čekanja je TimeoutStopSec servisa (posle nje SIGKILL svima).
program_dir=$(dirname "$(readlink -f "$0")")

start_cage() {
	started=$(date +%s)
	/usr/bin/cage -d -- "$program_dir/TopPos.Kiosk" &
	cage_pid=$!
}

stop() {
	interrupted=1
	stopping=1
	kiosk_pid=$(pgrep -P "$cage_pid" -x TopPos.Kiosk | head -n 1)
	if [ -n "$kiosk_pid" ]; then
		kill -TERM "$kiosk_pid" 2> /dev/null
	else
		# Kiosk još nije pokrenut ili je već izašao: nema šta da se završava.
		kill -TERM "$cage_pid" 2> /dev/null
	fi
}

# wait se prekida kad stigne signal (trap se izvrši odmah posle) i tada vraća >128, ne kod cage-a: prekinut wait se
# ponavlja i kad je cage u međuvremenu izašao (shell pamti njegov kod do sledećeg wait-a). 127 = kod je već preuzet
# (signal stigao posle završenog wait-a), pa ostaje prethodni; na prvom wait-u (cage ne postoji) ostaje 127.
wait_cage() {
	status=127
	while :; do
		interrupted=
		wait "$cage_pid"
		result=$?
		[ "$result" -eq 127 ] && break
		status=$result
		[ -z "$interrupted" ] && break
	done
}

stopping=
trap stop TERM INT
start_cage
wait_cage
# cage koji ne može da napravi GPU renderer (npr. VMware bez 3D: „Unable to create the wlroots renderer“) izađe odmah,
# pre kioska, a servis bi ga ponavljao na 2 s i svaki put prebacivao na tty1. Neuspeh u prvih nekoliko sekundi se zato
# ponavlja jednom sa softverskim iscrtavanjem (pixman): sporiji kiosk umesto praznog ekrana. Zadat WLR_RENDERER se poštuje.
if [ -z "$stopping" ] && [ "$status" -ne 0 ] && [ "$status" -ne 75 ] && [ -z "${WLR_RENDERER:-}" ] \
	&& [ $(($(date +%s) - started)) -lt 5 ]; then
	echo "cage je izašao odmah (kod $status), verovatno bez GPU iscrtavanja: ponovo sa WLR_RENDERER=pixman." >&2
	export WLR_RENDERER=pixman
	start_cage
	wait_cage
fi
# Kod cage-a je kod kioska (cage 0.2.0+): 75 posle ShutdownApplication servis ne ponavlja (RestartPreventExitStatus).
exit "$status"
