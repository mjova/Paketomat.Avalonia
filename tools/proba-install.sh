#!/usr/bin/env bash
# Proba deploy/linux/install.sh na test VM-u (F5, 29.11.2026): brava, čišćenje starih izdanja uz spisak snimaka Agenta,
# ponovljena instalacija, odbijanje drugog sadržaja i neispravne oznake, deinstalacija. Iz jednog paketa (publish.sh) pravi varijante sa
# oznakama p<vreme>-a … -f i instalira ih redom.
#
# SAMO za test VM bez Agenta i bez kiosk-a koji radi — NE na paketomatu. Na kraju je kiosk deinstaliran (sadržaj
# /opt/toppos-kiosk osim brave i jedinica obrisani; /etc, /var/lib i /var/log ostaju). Kiosk se ne pokreće.
#
#   deploy/linux/publish.sh                       # kao običan korisnik, jednom
#   sudo tools/proba-install.sh artifacts/toppos-kiosk-<oznaka>-linux-x64.tar.gz
set -euo pipefail

say() { printf '\n=== %s\n' "$*"; }
die() { printf '\nGREŠKA: %s\n' "$*" >&2; exit 1; }

[ "$(id -u)" -eq 0 ] || die "Pokrenuti kroz sudo."
[ $# -eq 1 ] && [ -f "$1" ] || die "Upotreba: sudo $0 <toppos-kiosk-…-linux-x64.tar.gz>"
package=$(readlink -f "$1")
agent=/var/lib/paketomat-agent
# Folder je stanje Agenta (ključevi, nadogradnja, snimci): proba ga na kraju briše, pa ne sme da radi ni uz Agent koji je
# instaliran, ni uz ostatak foldera. Ne brisati ga ručno da bi proba prošla — proba ide na VM bez Agenta.
if [ -e /opt/paketomat-agent ] || systemctl cat paketomat-agent.service > /dev/null 2>&1 \
	|| pgrep -f '[p]aketomat-agent' > /dev/null; then
	die "Na mašini je Paketomat Agent (/opt/paketomat-agent ili paketomat-agent.service) — proba je samo za VM bez Agenta."
fi
[ ! -e "$agent" ] || die "$agent postoji (stanje Agenta) — proba je samo za VM bez Agenta; folder ne brisati."
if systemctl is-active --quiet toppos-kiosk 2> /dev/null; then
	die "toppos-kiosk radi — zaustaviti ga pre probe (sudo systemctl stop toppos-kiosk)."
fi

prefix=/opt/toppos-kiosk
releases=$prefix/releases
work=$(mktemp -d)
holder=
cleanup() {
	[ -n "$holder" ] && kill "$holder" 2> /dev/null || true
	rm -rf "$work" "$agent"
}
trap cleanup EXIT

tar xzf "$package" -C "$work"
base=$(find "$work" -mindepth 1 -maxdepth 1 -type d | head -n 1)
[ -x "$base/install.sh" ] || die "U paketu nema install.sh."
run=p$(date +%H%M%S)
fails=0

ok() { printf 'OK   %s\n' "$*"; }
bad() { printf 'PAD  %s\n' "$*"; fails=$((fails + 1)); }

# variant <oznaka>: kopija paketa sa drugom oznakom (isti program; install.sh čita oznaku iz app/paketomat.ver).
variant() {
	cp -a "$base" "$work/$1"
	printf '%s\n' "$1" > "$work/$1/app/paketomat.ver"
}
# install_variant <oznaka> <očekivan kod>: install.sh iz varijante, izlaz u $work/<oznaka>.log.
install_variant() {
	local label=$1 expected=$2 status=0
	(cd "$work/$label" && ./install.sh) > "$work/$label.log" 2>&1 || status=$?
	if [ "$status" -eq "$expected" ]; then ok "install $label: kod $status"; else bad "install $label: kod $status (očekivano $expected) — $work/$label.log"; tail -n 5 "$work/$label.log"; fi
}
# expect_releases <opis> <oznaka koja mora postojati|!oznaka koja ne sme>...
expect_releases() {
	local what=$1 item
	shift
	for item in "$@"; do
		case "$item" in
			!*) [ ! -e "$releases/${item#!}" ] || { bad "$what: ${item#!} ne sme da postoji"; return; } ;;
			*) [ -d "$releases/$item" ] || { bad "$what: nema $item"; return; } ;;
		esac
	done
	ok "$what"
}
current_is() {
	if [ "$(readlink -f "$prefix/current")" = "$(readlink -f "$releases/$1")" ]; then ok "current → $1"; else bad "current → $(readlink -f "$prefix/current"), očekivano $1"; fi
}
log_has() {	# <oznaka> <tekst>
	if grep -qF -- "$2" "$work/$1.log"; then ok "$1: „$2“"; else bad "$1: nema „$2“ u logu"; fi
}

A=$run-a B=$run-b C=$run-c D=$run-d E=$run-e F=$run-f
for label in "$A" "$B" "$C" "$D" "$E" "$F"; do
	variant "$label"
done

say "1. Prva instalacija ($A)"
install_variant "$A" 0
current_is "$A"
[ "$(stat -c %a "$prefix/.install.lock")" = 600 ] && ok "brava 0600" || bad "brava $(stat -c %a "$prefix/.install.lock")"
[ "$(stat -c %a "$releases")" = 755 ] && ok "releases 755" || bad "releases $(stat -c %a "$releases")"
[ "$(stat -c %a /etc/toppos-kiosk)" = 755 ] && ok "/etc/toppos-kiosk 755" || bad "/etc/toppos-kiosk $(stat -c %a /etc/toppos-kiosk)"
sudo -u toppos test -x "$releases/$A/TopPos.Kiosk" && ok "toppos može da pokrene program" || bad "toppos ne može da pokrene program"

say "2. Novo izdanje ($B): prethodno ostaje"
install_variant "$B" 0
current_is "$B"
expect_releases "A ostaje kao prethodno" "$A" "$B"

say "3. Isto izdanje ponovo ($B): dovršava, bez čišćenja"
install_variant "$B" 0
log_has "$B" "istim sadržajem"
log_has "$B" "već bilo aktivno"
expect_releases "A i B ostaju" "$A" "$B"

say "4. Snimak Agenta čuva $A, novo izdanje $C"
mkdir -p "$agent/snapshots"
printf '%s\n' "$A" > "$agent/snapshots/releases-in-use"
install_variant "$C" 0
expect_releases "A (snimak), B (prethodno), C" "$A" "$B" "$C"

say "5. Opis snimaka bez spiska (agent 1.4.17), novo izdanje $D: bez čišćenja"
rm -f "$agent/snapshots/releases-in-use"
printf '{}' > "$agent/snapshots/snapshots.json"
install_variant "$D" 0
log_has "$D" "Čišćenje izdanja preskočeno"
expect_releases "ništa obrisano" "$A" "$B" "$C" "$D"

say "6. Bez snimaka, novo izdanje $E: ostaju samo D i E"
rm -rf "$agent"
install_variant "$E" 0
current_is "$E"
expect_releases "A, B, C obrisani" "$D" "$E" "!$A" "!$B" "!$C"

say "7. Brava zauzeta: izlaz 3 posle 120 s (čekanje)"
flock "$prefix/.install.lock" sleep 150 &
holder=$!
sleep 1
install_variant "$F" 3
kill "$holder" 2> /dev/null || true
wait "$holder" 2> /dev/null || true
holder=
expect_releases "F nije instaliran" "!$F"

say "8. Ista oznaka, drugi sadržaj ($E): odbijeno"
echo izmena >> "$work/$E/app/paketomat.ver.izmena"
install_variant "$E" 1
log_has "$E" "drugim sadržajem"
current_is "$E"

say "9. Neispravna oznaka: odbijena"
variant "$run-g"
printf '../x\n' > "$work/$run-g/app/paketomat.ver"
install_variant "$run-g" 1
log_has "$run-g" "Neispravna oznaka"

say "10. Deinstalacija: program i jedinica obrisani, konfiguracija ostaje; ponovljena je bez greške"
etc_before=$(ls -A /etc/toppos-kiosk 2> /dev/null | tr '\n' ' ')
# Prvi put instalirana skripta (/opt), drugi put iz paketa (/opt više ne postoji).
for pass in 1 2; do
	code=0
	script="$prefix/uninstall.sh"
	[ "$pass" -eq 1 ] || script="$base/uninstall.sh"
	"$script" > "$work/uninstall-$pass.log" 2>&1 || code=$?
	if [ "$code" -ne 0 ]; then
		printf '  PAD: uninstall.sh (prolaz %s) izlaz %s, očekivano 0\n' "$pass" "$code"; sed 's/^/    /' "$work/uninstall-$pass.log"
		fails=$((fails + 1))
	fi
done
# Ostaje samo folder sa bravom (ista brava i posle deinstalacije).
left=$(ls -A "$prefix" 2> /dev/null | tr '
' ' ')
if [ "$left" != ".install.lock " ] || [ -e /etc/systemd/system/toppos-kiosk.service ]; then
	echo "  PAD: posle deinstalacije u $prefix je „$left“ (očekivano samo .install.lock) ili jedinica postoji"; fails=$((fails + 1))
fi
if [ "$(ls -A /etc/toppos-kiosk 2> /dev/null | tr '\n' ' ')" != "$etc_before" ]; then
	echo "  PAD: /etc/toppos-kiosk se promenio"; fails=$((fails + 1))
fi

say "Ishod: $fails padova (kiosk je na kraju deinstaliran; ostaju /etc/toppos-kiosk i brava)"
[ "$fails" -eq 0 ]
