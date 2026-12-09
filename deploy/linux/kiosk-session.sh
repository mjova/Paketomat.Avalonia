#!/bin/sh
# Glavni proces servisa toppos-kiosk: pokreće cage sa kioskom i upravlja gašenjem. Servis ima KillMode=mixed, pa SIGTERM
# (systemctl stop/restart) dobija samo ova skripta. Ona ga prosleđuje kiosku i čeka da kiosk završi (zatvaranje
# kontrolera, završni upis u status.lock); kad kiosk izađe, cage izlazi sam. Da signal ide svima odjednom, cage bi ugasio
# prikaz dok kiosk još radi. Granica čekanja je TimeoutStopSec servisa (posle nje SIGKILL svima).
program_dir=$(dirname "$(readlink -f "$0")")

# Signal koji stigne pre nego što je PID novog cage-a poznat: start se preskače, ili se signal prosleđuje odmah posle
# starta. Stari PID se briše pre starta, da stop() ne gađa završen proces (PID može biti ponovo dodeljen).
start_cage() {
	cage_pid=
	[ -z "$stopping" ] || return 0
	started=$(date +%s)
	# XCURSOR_PATH (providna tema) samo za cage: kiosk bi preko libXcursor-a iz nje uzeo i strelicu koju prikazuje mišu.
	/usr/bin/cage -d -- /usr/bin/env -u XCURSOR_PATH "$program_dir/TopPos.Kiosk" &
	cage_pid=$!
	[ -z "$stopping" ] || stop
}

stop() {
	interrupted=1
	stopping=1
	[ -n "$cage_pid" ] || return 0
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
	# Gašenje traženo pre starta: nema procesa, izlaz kao posle urednog gašenja.
	[ -n "$cage_pid" ] || { status=0; return; }
	while :; do
		interrupted=
		wait "$cage_pid"
		result=$?
		[ "$result" -eq 127 ] && break
		status=$result
		[ -z "$interrupted" ] && break
	done
}

# VMware (vmwgfx): cage sa GPU iscrtavanjem pravi slike koje RustDesk-ovo DRM hvatanje ne čita (klijent stoji na „waiting for
# image“), pa se odmah crta softverski. Na pravom hardveru ostaje GPU; vrednost zadata spolja (drop-in) ima prednost.
if [ -z "${WLR_RENDERER:-}" ]; then
	for driver in /sys/class/drm/card[0-9]*/device/driver; do
		if [ "$(basename "$(readlink -f "$driver")")" = vmwgfx ]; then
			export WLR_RENDERER=pixman
			break
		fi
	done
fi

# Kursor (odluke korisnika 8. i 9.12.2026): skriven, a kiosk ga prikazuje dok se miš pomera (operater preko RustDesk-a).
# - Softverski, na svakom računaru: kursor u posebnoj ravni (hardverski) RustDesk-ovo DRM hvatanje ne vidi, a VMware konzola
#   prikazuje kursor čim ravan ima sliku, i kad je potpuno providna (proba na .82 9.12.2026).
# - Providna tema za cage: cage crta svoj kursor (u centru ekrana) čim postoji pokazivač (i virtuelni miš RustDesk-a), sve
#   dok pokazivač ne uđe u prozor kioska. Cage ne čita XCURSOR_THEME: wlroots učitava temu „default“ sa XCURSOR_PATH.
# Vrednosti zadate spolja imaju prednost.
export WLR_NO_HARDWARE_CURSORS="${WLR_NO_HARDWARE_CURSORS:-1}"
export XCURSOR_PATH="${XCURSOR_PATH:-$program_dir/cursors}"

stopping=
cage_pid=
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
