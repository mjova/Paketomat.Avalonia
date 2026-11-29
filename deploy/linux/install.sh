#!/usr/bin/env bash
# Instalacija kioska iz paketa (publish.sh) na Debian 13 / 12 ili Ubuntu 24.04 — pokreće root iz raspakovanog paketa.
# Radi i u chroot-u Debian instalera (iso/toppos-late.sh, apt iz lokalnog repozitorijuma ISO-a): servise tamo samo
# uključuje, ne pokreće.
#   sudo ./install.sh [--config <app-configuration.json>] [--kiosk-boot]
# Bez --kiosk-boot: program, servis, korisnik i podešavanja su na mestu, ali se pri boot-u i dalje diže postojeći desktop;
# servis se pokreće ručno (systemctl start toppos-kiosk). Sa --kiosk-boot: boot-mode.sh kiosk (multi-user.target sa
# servisom, desktop se ne diže). Povratak: sudo /opt/toppos-kiosk/boot-mode.sh desktop (doc/deploy-linux.md).
set -euo pipefail
cd "$(dirname "$0")"

config=
kiosk_boot=0
while [ $# -gt 0 ]; do
	case "$1" in
		--config) config="$2"; shift 2 ;;
		--kiosk-boot) kiosk_boot=1; shift ;;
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
prefix=/opt/toppos-kiosk
release="$prefix/releases/$label"
etc=/etc/toppos-kiosk

# Brava instalacije (dogovor sa Agentom, doc/deploy-linux.md „Izdanja, brava i snimak Agenta“): ista brava drži Agent dok
# pravi ili vraća snimak (i instalira izdanje), da snimak ne nastane usred instalacije. Folder je root 755, pa bravu ne
# može da drži toppos. Za ceo tok, uključujući čišćenje.
mkdir -p "$prefix"
chmod 755 "$prefix"
exec 9> "$prefix/.install.lock"
if ! flock -w 120 9; then
	echo "Instalacija nije moguća: brava $prefix/.install.lock je zauzeta (Agent pravi ili vraća snimak, ili druga instalacija)." >&2
	exit 3
fi

# Instalirano izdanje se ne prepisuje (servis ga možda koristi); provera pre bilo kakve izmene sistema.
if [ -e "$release" ]; then
	echo "Izdanje $label je već instalirano ($release). Novi paket ima novu oznaku (publish.sh)." >&2
	exit 1
fi

# Zavisnosti: paketi.txt (isti spisak koristi iso/napravi-iso.sh za lokalni repozitorijum ISO-a) i ICU (globalizacija
# .NET-a), čije ime zavisi od izdanja (libicu76 na Debianu 13, libicu72 na Debianu 12, libicu74 na Ubuntu 24.04).
apt-get update
icu=$(apt-cache search --names-only '^libicu[0-9]+$' | awk '{ print $1 }' | sort -V | tail -n 1)
if [ -z "$icu" ]; then
	echo "Paket libicuNN nije nađen u apt izvorima." >&2
	exit 1
fi
# shellcheck disable=SC2046
DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends $(grep -v '^#' paketi.txt) "$icu"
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
mkdir -p "$prefix/releases"
staging=$(mktemp -d "$prefix/releases/.staging-XXXXXX")
trap 'rm -rf "$staging"' EXIT
cp -a app/. "$staging/"
chmod 755 "$staging" "$staging/TopPos.Kiosk" "$staging/kiosk-session.sh"
chown -R root:root "$staging"
mv -T "$staging" "$release"
trap - EXIT
previous=$(readlink -f "$prefix/current" 2> /dev/null || true)
ln -sfn "$release" "$prefix/.current-new"
mv -T "$prefix/.current-new" "$prefix/current"
install -m 755 boot-mode.sh "$prefix/boot-mode.sh"
install -m 755 podesi-kiosk.sh "$prefix/podesi-kiosk.sh"

# Konfiguracija: postojeći fajlovi se ne diraju (podešavanja mašine); app-configuration.json samo uz --config.
mkdir -p "$etc"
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

# --- čišćenje izdanja (početak) ---
# Stara izdanja se brišu, osim: novog, prethodnog aktivnog (vraćanje promenom linka) i onih na koja pokazuju snimci
# Agenta (releases-in-use: ime foldera po redu, LF). Fajla nema = Agent nema snimaka. Fajl koji ne može da se pročita ili
# ima red koji nije ime foldera: čišćenje se preskače (bolje višak izdanja nego snimak bez programa).
clean_releases() {	# <releases folder> <fajl snimaka> <ime koje ostaje>...
	local releases=$1 in_use=$2
	shift 2
	local -A keep=()
	local name dir
	for name in "$@"; do
		[ -n "$name" ] && keep[$name]=1
	done
	if [ -e "$in_use" ]; then
		if [ ! -r "$in_use" ]; then
			echo "Čišćenje izdanja preskočeno: $in_use nije čitljiv." >&2
			return 0
		fi
		while IFS= read -r name || [ -n "$name" ]; do
			if ! [[ "$name" =~ ^[A-Za-z0-9._-]+$ ]] || [ "$name" = . ] || [ "$name" = .. ]; then
				echo "Čišćenje izdanja preskočeno: neispravan red u $in_use." >&2
				return 0
			fi
			keep[$name]=1
		done < "$in_use" || { echo "Čišćenje izdanja preskočeno: čitanje $in_use nije uspelo." >&2; return 0; }
	fi
	for dir in "$releases"/*; do
		[ -d "$dir" ] && [ ! -L "$dir" ] || continue
		name=${dir##*/}
		[ -n "${keep[$name]:-}" ] && continue
		rm -rf -- "$dir"
		echo "Obrisano staro izdanje $name."
	done
}
# --- čišćenje izdanja (kraj) ---
clean_releases "$prefix/releases" /var/lib/paketomat-agent/snapshots/releases-in-use "$label" "${previous##*/}"

if [ "$kiosk_boot" -eq 1 ]; then
	"$prefix/boot-mode.sh" kiosk
	echo "Restart: systemctl reboot. Povratak na desktop: sudo $prefix/boot-mode.sh desktop."
else
	echo "Instalirano. Ručno pokretanje: systemctl start toppos-kiosk (prelazi na tty1 — ne pored desktopa na tty1, doc/deploy-linux.md)."
fi
echo "Izdanje $label u $release."
