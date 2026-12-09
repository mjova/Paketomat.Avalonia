#!/usr/bin/env bash
# Instalacija kioska iz paketa (publish.sh) na Debian 13 / 12 ili Ubuntu 24.04 — pokreće root iz raspakovanog paketa.
# Radi i u chroot-u Debian instalera (iso/toppos-late.sh, apt iz lokalnog repozitorijuma ISO-a): servise tamo samo
# uključuje, ne pokreće.
#   sudo ./install.sh [--config <app-configuration.json>] [--kiosk-boot]
# Bez --kiosk-boot: program, servis, korisnik i podešavanja su na mestu, ali se pri boot-u i dalje diže postojeći desktop;
# servis se pokreće ručno (systemctl start toppos-kiosk). Sa --kiosk-boot: boot-mode.sh kiosk (multi-user.target sa
# servisom, desktop se ne diže). Povratak: sudo /opt/toppos-kiosk/boot-mode.sh desktop (doc/info/deploy-linux.md).
# --deb: poziv iz postinst-a paketa toppos-kiosk (.deb omotač, tools/TopPos.Release): bez apt-get-a.
# Servis se nikad ne gasi ni ne pokreće (pokrenut kiosk radi dalje iz svog izdanja do restarta). Izlaz: 0 = instalirano
# (i ponovljena instalacija istog sadržaja), 1 = greška, 2 = argumenti, 3 = brava zauzeta (posle 120 s).
set -euo pipefail
cd "$(dirname "$0")"

config=
kiosk_boot=0
deb=0
while [ $# -gt 0 ]; do
	case "$1" in
		--config) config="$2"; shift 2 ;;
		--kiosk-boot) kiosk_boot=1; shift ;;
		--deb) deb=1; shift ;;
		*) echo "Nepoznat argument: $1" >&2; exit 2 ;;
	esac
done

if [ "$(id -u)" -ne 0 ]; then
	echo "Pokrenuti kao root (sudo)." >&2
	exit 1
fi
if [ ! -x "$(command -v apt-get)" ]; then
	echo "Podržani su Debian i Ubuntu (apt-get)." >&2
	exit 1
fi
if [ -n "$config" ] && [ ! -f "$config" ]; then
	echo "Nema fajla $config." >&2
	exit 1
fi

label=$(cat app/paketomat.ver)
# Oznaka je ime foldera izdanja (i ime u spisku snimaka Agenta): jedno ime, bez putanje.
if ! [[ "$label" =~ ^[A-Za-z0-9._-]+$ ]] || [ "$label" = . ] || [ "$label" = .. ]; then
	echo "Neispravna oznaka izdanja u app/paketomat.ver: „$label“ (dozvoljeno [A-Za-z0-9._-])." >&2
	exit 1
fi
prefix=/opt/toppos-kiosk
release="$prefix/releases/$label"
etc=/etc/toppos-kiosk

# Zavisnosti: paketi.txt (isti spisak koristi iso/napravi-iso.sh za lokalni repozitorijum ISO-a) i ICU (globalizacija
# .NET-a), čije ime zavisi od izdanja (libicu76 na Debianu 13, libicu72 na Debianu 12, libicu74 na Ubuntu 24.04). Iz .deb-a
# (--deb, postinst) ih je već rešio apt (Depends), a apt-get se iz postinst-a i ne sme pozvati (dpkg drži svoju bravu).
# Pre brave instalacije: apt može usput da dovrši nepodešen paket toppos-kiosk, čiji postinst (install.sh --deb) uzima
# istu bravu — da je ova skripta drži, čekali bi jedno drugo.
if [ "$deb" -eq 0 ]; then
	apt-get update
	icu=$(apt-cache search --names-only '^libicu[0-9]+$' | awk '{ print $1 }' | sort -V | tail -n 1)
	if [ -z "$icu" ]; then
		echo "Paket libicuNN nije nađen u apt izvorima." >&2
		exit 1
	fi
	# shellcheck disable=SC2046
	DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends $(grep -v '^#' paketi.txt) "$icu"
fi
# Brava instalacije (dogovor sa Agentom, doc/info/deploy-linux.md „Izdanja, brava i snimak Agenta“): ista brava drži Agent dok
# pravi ili vraća snimak (i instalira izdanje), da snimak ne nastane usred instalacije. Folder je root 755, pa bravu ne
# može da drži toppos. Za ceo tok, uključujući čišćenje.
# Fajl brave samo za root (0600): ko može da ga otvori, može i da drži flock i blokira instalaciju i Agenta.
mkdir -p "$prefix"
chmod 755 "$prefix"
old_umask=$(umask)
umask 077
exec 9>> "$prefix/.install.lock"
umask "$old_umask"
chmod 600 "$prefix/.install.lock"
if ! flock -w 120 9; then
	echo "Instalacija nije moguća: brava $prefix/.install.lock je zauzeta (Agent pravi ili vraća snimak, ili druga instalacija)." >&2
	exit 3
fi

# Instalirano izdanje se ne prepisuje (servis ga možda koristi); provera pre bilo kakve izmene sistema. Isti sadržaj
# (prekinuta instalacija istog paketa, ili ponovljena) se ne kopira ponovo, a ostali koraci se dovršavaju.
complete_existing=0
if [ -e "$release" ]; then
	if [ -d "$release" ] && [ ! -L "$release" ] && diff -rq app "$release" > /dev/null 2>&1; then
		complete_existing=1
		echo "Izdanje $label je već na disku sa istim sadržajem: dovršavaju se ostali koraci instalacije."
	else
		echo "Izdanje $label je već instalirano ($release), sa drugim sadržajem. Novi paket ima novu oznaku (publish.sh)." >&2
		exit 1
	fi
fi

# cage pre 0.2.0 (Debian 12) ne vraća izlazni kod kioska, pa servis kiosk posle ShutdownApplication (kod 75) ponovo pokrene.
cage_version=$(dpkg-query -W -f '${Version}' cage)
if dpkg --compare-versions "$cage_version" lt 0.2.0; then
	echo "UPOZORENJE: cage $cage_version ne vraća izlazni kod kioska (treba 0.2.0+, Debian 13); posle gašenja na zahtev Agenta servis ponovo pokreće kiosk." >&2
fi

# U chroot-u instalera systemd ne radi: systemctl cat i enable --now tamo padaju (systemd 257), pa se jedinica čita sa
# diska, a servisi se samo uključuju (pokreće ih prvi boot).
running=0
if [ -d /run/systemd/system ]; then
	running=1
fi

# seatd daje ekran i ulaz članovima grupe iz svog servisa (seatd -g <grupa>; Debian: video).
if [ "$running" -eq 1 ]; then
	seatd_unit=$(systemctl cat seatd.service)
else
	# Redosled kao kod systemd-a: jedinica paketa, zamena u /etc, pa dopune (poslednji ExecStart važi).
	seatd_unit=$(cat /usr/lib/systemd/system/seatd.service /etc/systemd/system/seatd.service \
		/etc/systemd/system/seatd.service.d/*.conf 2> /dev/null || true)
fi
seat_group=$(printf '%s\n' "$seatd_unit" | sed -n 's/^ExecStart=.*[[:space:]]-g[[:space:]]*\([^[:space:]]*\).*/\1/p' | tail -n 1)
if [ -z "$seat_group" ]; then
	echo "seatd.service nema grupu (-g): soket bi bio samo za root-a. Podesiti seatd ili dopuniti install.sh." >&2
	exit 1
fi
systemctl enable seatd.service
if [ "$running" -eq 1 ]; then
	systemctl start seatd.service
fi

# Korisnik programa: dialout za serijske uređaje (kontroler vrata, skener, POS), grupa seatd-a za ekran i touch, audio
# za zvuk (LibVLC preko ALSA, bez korisničke sesije i PipeWire-a).
groups="dialout,audio,$seat_group"
if ! id toppos > /dev/null 2>&1; then
	useradd --system --create-home --home-dir /home/toppos --shell /usr/sbin/nologin --groups "$groups" toppos
else
	usermod --append --groups "$groups" toppos
fi

# Program: svako izdanje u svom folderu, „current“ pokazuje na aktivno (vraćanje = promena linka). Novo izdanje se kopira
# pored pa preimenuje, a link se menja atomski — prekid instalacije ne ostavlja „current“ na nepotpunom izdanju.
# Prava foldera izričito (ne iz umask-a root-a: sa 077 toppos ne bi prošao do programa ni konfiguracije).
install -d -m 755 -o root -g root "$prefix/releases"
# Vlasnik root i prava za toppos (čitanje, prolaz kroz foldere; izvršni fajlovi) izričito, i za izdanje koje je već na
# disku: paket raspakovan pod umask-om 077 bi inače ostao nečitljiv za kiosk.
fix_release_permissions() {	# <folder izdanja>
	chown -R root:root "$1"
	chmod -R u+rwX,go=rX "$1"
	chmod 755 "$1/TopPos.Kiosk" "$1/kiosk-session.sh" "$1/detect.sh"
}
if [ "$complete_existing" -eq 0 ]; then
	staging=$(mktemp -d "$prefix/releases/.staging-XXXXXX")
	trap 'rm -rf "$staging"' EXIT
	cp -a app/. "$staging/"
	fix_release_permissions "$staging"
	mv -T "$staging" "$release"
	trap - EXIT
else
	fix_release_permissions "$release"
fi
install -m 755 boot-mode.sh "$prefix/boot-mode.sh"
install -m 755 podesi-kiosk.sh "$prefix/podesi-kiosk.sh"
# Deinstalacija (Agent: izdanje bez nje odbija sa „nadogradi izdanje“): uvek iz poslednjeg instaliranog izdanja; atomski,
# jer je posle uklanjanja paketa jedina kopija za ponavljanje prekinute deinstalacije.
uninstall_copy=$(mktemp "$prefix/.uninstall.sh.XXXXXX")
install -m 755 uninstall.sh "$uninstall_copy"
mv -fT "$uninstall_copy" "$prefix/uninstall.sh"

# Konfiguracija: postojeći fajlovi se ne diraju (podešavanja mašine); app-configuration.json samo uz --config.
install -d -m 755 -o root -g root "$etc"
if [ ! -f "$etc/serilog.json" ]; then
	install -m 644 serilog.json "$etc/serilog.json"
fi
if [ -n "$config" ]; then
	install -m 640 -o root -g toppos "$config" "$etc/app-configuration.json.novo"
	mv "$etc/app-configuration.json.novo" "$etc/app-configuration.json"
fi
if [ -f "$etc/app-configuration.json" ]; then
	# Lozinke servisa i ključevi POS-a: čita samo kiosk (grupa toppos). I za konfiguraciju iz ranije instalacije (bila 644).
	chown root:toppos "$etc/app-configuration.json"
	chmod 640 "$etc/app-configuration.json"
else
	echo "Napomena: nema $etc/app-configuration.json — kiosk čeka konfiguraciju (poruka na ekranu) i sam se ponovo pokreće kad stigne (Agent, podesi-kiosk.sh ili --config)." >&2
fi

install -m 644 toppos-kiosk.service /etc/systemd/system/toppos-kiosk.service
# Ranija proba (logind sesija, PAMName) je ostavljala PAM fajl.
rm -f /etc/pam.d/toppos-kiosk

# Uređaj ne sme da zaspi (Debian VM: KDE je posle 15 min bez unosa uspavao gosta usred rada kioska).
systemctl mask sleep.target suspend.target hibernate.target hybrid-sleep.target
if [ "$running" -eq 1 ]; then
	systemctl daemon-reload
fi

# Boot u kiosk (--kiosk-boot) pre zamene izdanja: ako systemctl enable/set-default padne, aktivno ostaje staro izdanje.
if [ "$kiosk_boot" -eq 1 ]; then
	"$prefix/boot-mode.sh" kiosk
fi

# Aktivno izdanje se menja POSLEDNJE (dogovor sa Agentom): sve što može da padne (jedinica, konfiguracija, maske,
# daemon-reload, --kiosk-boot) je pre, pa neuspeh ostavlja staro izdanje aktivnim. Posle zamene ide samo čišćenje (ne
# obara instalaciju).
previous=$(readlink -f "$prefix/current" 2> /dev/null || true)
ln -sfn "$release" "$prefix/.current-new"
mv -T "$prefix/.current-new" "$prefix/current"

# --- čišćenje izdanja (početak) ---
# Stara izdanja se brišu, osim: novog, prethodnog aktivnog (vraćanje promenom linka) i onih na koja pokazuju snimci
# Agenta (releases-in-use: ime foldera po redu, LF). Ni spiska ni opisa snimaka = Agent nema snimaka. Čišćenje se
# preskače (bolje višak izdanja nego snimak bez programa) kad: postoji opis snimaka (snapshots.json) a spisak ne (snimci
# agenta 1.4.17, pre prvog starta novijeg), spisak nije običan fajl, ne može da se pročita ili ima red koji nije ime
# foldera.
clean_releases() {	# <releases folder> <spisak izdanja snimaka> <opis snimaka> <ime koje ostaje>...
	local releases=$1 in_use=$2 descriptor=$3
	shift 3
	local -A keep=()
	local name dir
	for name in "$@"; do
		[ -n "$name" ] && keep[$name]=1
	done
	if [ ! -e "$in_use" ] && [ -e "$descriptor" ]; then
		echo "Čišćenje izdanja preskočeno: postoji $descriptor, a nema $in_use (Agent još nije upisao spisak)." >&2
		return 0
	fi
	if [ -e "$in_use" ] || [ -L "$in_use" ]; then
		if [ ! -f "$in_use" ] || [ -L "$in_use" ]; then
			echo "Čišćenje izdanja preskočeno: $in_use nije običan fajl." >&2
			return 0
		fi
		# Provera nad samim bajtovima fajla, pre ijednog brisanja: svaki red (i prazan, i poslednji bez LF, i sa NUL ili CR)
		# mora biti ime foldera. grep: 1 = nema neispravnog reda, 0 = ima, 2 = greška čitanja.
		local status=0
		LC_ALL=C grep -qavE '^[A-Za-z0-9._-]+$' -- "$in_use" || status=$?
		if [ "$status" -eq 1 ]; then
			status=0
			LC_ALL=C grep -qaxE '\.{1,2}' -- "$in_use" || status=$?
		fi
		if [ "$status" -ne 1 ]; then
			echo "Čišćenje izdanja preskočeno: $in_use ima neispravan red ili se ne može pročitati." >&2
			return 0
		fi
		# Funkcija se zove i iz || (tada set -e ne važi u njoj), pa se greške proveravaju izričito.
		local -a names=()
		if ! mapfile -t names < "$in_use"; then
			echo "Čišćenje izdanja preskočeno: čitanje $in_use nije uspelo." >&2
			return 0
		fi
		for name in "${names[@]}"; do
			keep[$name]=1
		done
	fi
	for dir in "$releases"/*; do
		[ -d "$dir" ] && [ ! -L "$dir" ] || continue
		name=${dir##*/}
		[ -n "${keep[$name]:-}" ] && continue
		if rm -rf -- "$dir"; then
			echo "Obrisano staro izdanje $name."
		else
			echo "UPOZORENJE: brisanje starog izdanja $name nije uspelo." >&2
		fi
	done
}

# Izdanja iz kojih kiosk upravo radi (instalacija ne restartuje servis, pa to ne mora biti ni novo ni prethodno): ime po
# redu. Neuspeh (proces postoji, a ne zna se iz kog izdanja je) = izlaz 1, pa se čišćenje preskače.
running_releases() {	# <releases folder>
	local releases=$1 pid exe pids status=0
	# pgrep: 0 = ima procesa, 1 = nema, ostalo (i bez pgrep-a) = ne zna se.
	pids=$(pgrep -x TopPos.Kiosk) || status=$?
	[ "$status" -le 1 ] || return 1
	for pid in $pids; do
		if ! exe=$(readlink -f "/proc/$pid/exe"); then
			[ -e "/proc/$pid" ] || continue	# izašao u međuvremenu
			return 1
		fi
		case "$exe" in
			"$releases"/*/*)
				exe=${exe#"$releases"/}
				printf '%s\n' "${exe%%/*}"
				;;
		esac
	done
}
# --- čišćenje izdanja (kraj) ---
snapshots=/var/lib/paketomat-agent/snapshots
# Kanonske putanje (previous i /proc/<pid>/exe su razrešene i kad /opt prolazi kroz link).
releases_real=$(readlink -f "$prefix/releases" || true)
release_real=$(readlink -f "$release" || true)
if [ -z "$releases_real" ] || [ -z "$release_real" ]; then
	echo "Čišćenje izdanja preskočeno: putanja izdanja se ne može razrešiti." >&2
elif [ "$previous" = "$release_real" ]; then
	# Ponovljena (ili dovršena prekinuta) instalacija aktivnog izdanja: pravo prethodno izdanje se više ne zna.
	echo "Čišćenje izdanja preskočeno: izdanje $label je već bilo aktivno."
elif running=$(running_releases "$releases_real"); then
	mapfile -t running_names <<< "$running"
	clean_releases "$prefix/releases" "$snapshots/releases-in-use" "$snapshots/snapshots.json" "$label" "${previous##*/}" \
		"${running_names[@]}" || echo "UPOZORENJE: čišćenje starih izdanja nije uspelo; izdanje $label je instalirano." >&2
else
	echo "Čišćenje izdanja preskočeno: ne zna se iz kog izdanja kiosk radi." >&2
fi

if [ "$kiosk_boot" -eq 1 ]; then
	echo "Restart: systemctl reboot. Povratak na desktop: sudo $prefix/boot-mode.sh desktop."
else
	echo "Instalirano. Ručno pokretanje: systemctl start toppos-kiosk (prelazi na tty1 — ne pored desktopa na tty1, doc/info/deploy-linux.md)."
fi
echo "Izdanje $label u $release."
