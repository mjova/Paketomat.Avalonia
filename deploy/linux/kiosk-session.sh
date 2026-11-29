#!/bin/sh
# Glavni proces servisa toppos-kiosk: pokreće cage sa kioskom i upravlja gašenjem. Servis ima KillMode=mixed, pa SIGTERM
# (systemctl stop/restart) dobija samo ova skripta. Ona ga prosleđuje kiosku i čeka da kiosk završi (zatvaranje
# kontrolera, završni upis u status.lock); kad kiosk izađe, cage izlazi sam. Da signal ide svima odjednom, cage bi ugasio
# prikaz dok kiosk još radi. Granica čekanja je TimeoutStopSec servisa (posle nje SIGKILL svima).
program_dir=$(dirname "$(readlink -f "$0")")

/usr/bin/cage -d -- "$program_dir/TopPos.Kiosk" &
cage_pid=$!

stop() {
	interrupted=1
	kiosk_pid=$(pgrep -P "$cage_pid" -x TopPos.Kiosk | head -n 1)
	if [ -n "$kiosk_pid" ]; then
		kill -TERM "$kiosk_pid" 2> /dev/null
	else
		# Kiosk još nije pokrenut ili je već izašao: nema šta da se završava.
		kill -TERM "$cage_pid" 2> /dev/null
	fi
}
trap stop TERM INT

# wait se prekida kad stigne signal (trap se izvrši odmah posle) i tada vraća >128, ne kod cage-a: prekinut wait se
# ponavlja i kad je cage u međuvremenu izašao (shell pamti njegov kod do sledećeg wait-a). 127 = kod je već preuzet
# (signal stigao posle završenog wait-a), pa ostaje prethodni; na prvom wait-u (cage ne postoji) ostaje 127.
status=127
while :; do
	interrupted=
	wait "$cage_pid"
	result=$?
	[ "$result" -eq 127 ] && break
	status=$result
	[ -z "$interrupted" ] && break
done
# Kod cage-a je kod kioska (cage 0.2.0+): 75 posle ShutdownApplication servis ne ponavlja (RestartPreventExitStatus).
exit "$status"
