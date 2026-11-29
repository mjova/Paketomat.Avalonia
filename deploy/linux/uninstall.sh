#!/usr/bin/env bash
# Deinstalacija kiosk-a (dogovor sa Agentom 29.11.2026; odluka korisnika: konfiguracija i stanje ostaju, kao apt remove;
# izdanja i program se brišu). install.sh je postavlja u /opt/toppos-kiosk (i nalazi se u paketu, u
# /usr/lib/toppos-kiosk/paket); pokreće root — Agent posle ShutdownApplication i systemctl stop (systemd-run
# --unit=toppos-kiosk-install), ili ručno:
#   sudo /opt/toppos-kiosk/uninstall.sh
# Briše: servis (jedinica, boot u kiosk), paket toppos-kiosk (bez autoremove; zavisnosti postaju ručno instalirane) i
# sadržaj /opt/toppos-kiosk (izdanja, current, skripte). Ostaju: folder /opt/toppos-kiosk sa bravom .install.lock (ista
# brava za install.sh i Agenta i posle deinstalacije), /etc/toppos-kiosk, /var/lib/toppos-kiosk, /var/log/toppos-kiosk,
# korisnik toppos, seatd, maske spavanja i zavisnosti. Snimke Agenta briše Agent posle izlaza 0.
# Ponovljiva: prekinuta deinstalacija se dovršava ponovnim pokretanjem (skripta u /opt se briše poslednja).
# Izlaz: 0 = uklonjeno (i kad nema šta), 1 = greška, 2 = argumenti, 3 = brava zauzeta (posle 120 s).
set -euo pipefail
# Ugovor sa Agentom zna samo 0, 1, 2 i 3: neuspela komanda (apt-get 100, systemctl 5, ...) izlazi sa 1, uz izvorni kod.
trap 'code=$?; echo "Deinstalacija nije uspela: red $LINENO, izlaz $code." >&2; exit 1' ERR

if [ $# -gt 0 ]; then
	echo "Upotreba: sudo $0 (bez argumenata)" >&2
	exit 2
fi
if [ "$(id -u)" -ne 0 ]; then
	echo "Pokrenuti kao root (sudo)." >&2
	exit 1
fi

prefix=/opt/toppos-kiosk
unit=/etc/systemd/system/toppos-kiosk.service
wants=/etc/systemd/system/multi-user.target.wants/toppos-kiosk.service
running=0
if [ -d /run/systemd/system ]; then
	running=1
fi

# Poziv kopije iz paketa (/usr/lib/toppos-kiosk/paket: prva instalacija čiji je postinst pao pre install.sh): kopija u
# /opt pre svega (atomski, preko postojeće), jer apt-get remove briše paket — prekinuta deinstalacija se ponavlja iz /opt.
if [ "$(readlink -f "$0")" != "$prefix/uninstall.sh" ]; then
	mkdir -p "$prefix"
	chmod 755 "$prefix"
	copy=$(mktemp "$prefix/.uninstall.sh.XXXXXX")
	install -m 755 "$0" "$copy"
	mv -fT "$copy" "$prefix/uninstall.sh"
fi

# Stanje paketa (dpkg-query: 0 = poznat, 1 = nepoznat, drugo = greška dpkg baze → izlaz 1, pre izmena).
package_present() {	# → 0 = instaliran (nije „not-installed“ ni „config-files“), 1 = nije
	local code=0 status
	status=$(dpkg-query -W -f '${db:Status-Abbrev}' toppos-kiosk 2> /dev/null) || code=$?
	if [ "$code" -gt 1 ]; then
		echo "Stanje paketa toppos-kiosk se ne može pročitati (dpkg-query izlaz $code)." >&2
		exit 1
	fi
	[ "$code" -eq 0 ] && [ "${status:1:1}" != n ] && [ "${status:1:1}" != c ]
}

# Paket (.deb omotač), pre brave kiosk-a: postinst nepodešenog paketa (dpkg --configure -a) drži dpkg bravu i čeka
# .install.lock, pa bi obrnut redosled čekao jedno drugo (isto kao apt-get u install.sh). Pre jedinice: neuspeh ostavlja
# servis i current, pa Agent može ponovo da pokrene kiosk. Paket nema prerm/postrm: uklanjanje briše samo
# /usr/lib/toppos-kiosk/paket.
if package_present; then
	# Zavisnosti (cage, seatd, ... iz Depends) ostaju i posle kasnijeg apt autoremove: instalirane postaju ručno
	# instalirane. Bez toga se paket ne uklanja.
	depends=$(dpkg-query -W -f '${Depends}' toppos-kiosk)
	# Zasebna dodela: greška u cevovodu (pipefail) prekida skriptu, a u „for … in $(…)“ bi prošla neprimećeno.
	names=$(printf '%s\n' "$depends" | tr ',|' '\n\n' | sed 's/(.*)//; s/:.*//; s/[[:space:]]//g')
	manual=()
	for name in $names; do
		[ -n "$name" ] || continue
		code=0
		dependency=$(dpkg-query -W -f '${db:Status-Abbrev}' "$name" 2> /dev/null) || code=$?
		if [ "$code" -gt 1 ]; then
			echo "Stanje paketa $name se ne može pročitati (dpkg-query izlaz $code)." >&2
			exit 1
		fi
		# Na disku u bilo kom obliku (i raspakovan ili sa okidačem na čekanju): dpkg ga kasnije dovrši sa automatskom oznakom.
		if [ "$code" -eq 0 ] && [ -n "${dependency:1:1}" ] && [ "${dependency:1:1}" != n ] && [ "${dependency:1:1}" != c ]; then
			manual+=("$name")
		fi
	done
	if [ "${#manual[@]}" -gt 0 ]; then
		apt-mark manual "${manual[@]}" > /dev/null
	fi
	echo "Uklanjam paket toppos-kiosk."
	DEBIAN_FRONTEND=noninteractive apt-get remove -y -o DPkg::Lock::Timeout=120 -o APT::Get::AutomaticRemove=false toppos-kiosk
fi

# Ista brava kao install.sh i Agent (snimak, vraćanje, instalacija). Folder i fajl brave ostaju posle deinstalacije: novi
# fajl na istoj putanji bi bio druga brava za onoga ko čeka na obrisanom.
mkdir -p "$prefix"
chmod 755 "$prefix"
old_umask=$(umask)
umask 077
exec 9>> "$prefix/.install.lock"
umask "$old_umask"
chmod 600 "$prefix/.install.lock"
if ! flock -w 120 9; then
	echo "Deinstalacija nije moguća: brava $prefix/.install.lock je zauzeta (Agent pravi ili vraća snimak, ili instalacija)." >&2
	exit 3
fi
# Pod bravom ponovo: .deb instalacija između apt koraka i brave bi postavila izdanje koje bi ovde bilo obrisano, a dpkg bi
# ga i dalje vodio; vraćanje izdanja (pod istom bravom) je moglo ponovo da pokrene servis.
if package_present; then
	echo "Paket toppos-kiosk je u međuvremenu ponovo instaliran — deinstalacija prekinuta, ponoviti je." >&2
	exit 1
fi
# Servis: Agent ga je već zaustavio (posle ShutdownApplication); ručni poziv ga gasi ovde (SIGTERM, uredno gašenje). Tek
# pod bravom (zauzeta brava ne ostavlja ugašen kiosk) i uvek, ne samo kad je aktivan: i tokom čekanja na restart
# (Restart=always) bi se kiosk inače ponovo pokrenuo.
# Po tome šta systemd zna, ne po fajlu: servis učitan pre brisanja fajla radi i bez njega.
if [ "$running" -eq 1 ] && [ "$(systemctl show -p LoadState --value toppos-kiosk.service)" != not-found ]; then
	systemctl stop toppos-kiosk.service
fi

# Boot: samo ako je kiosk bio uključen za boot (link postoji i kad je servis maskiran — GRUB izlaz — a disable ga tada ne
# briše). Podrazumevani cilj se vraća kao boot-mode.sh desktop: graphical.target ako postoji display manager; inače ostaje.
# Oznaka .desktop-ceka pre brisanja linka: prekid posle brisanja ne gubi trag da treba vratiti desktop, a desktop se ne
# uključuje dok je kiosk još uključen za boot.
desktop_pending="$prefix/.desktop-ceka"
if [ -e "$wants" ] || [ -L "$wants" ]; then
	touch "$desktop_pending"
	# Ponovljena deinstalacija: jedinice možda više nema, pa disable pada — važan je link, koji se briše svakako.
	if [ "$running" -eq 1 ]; then
		systemctl disable toppos-kiosk.service 2> /dev/null || true
	fi
	rm -f "$wants"
fi
if [ -e "$desktop_pending" ]; then
	if [ -e /etc/systemd/system/display-manager.service ]; then
		default=$(systemctl get-default)
		if [ "$default" = multi-user.target ]; then
			systemctl set-default graphical.target
		fi
	fi
	rm -f "$desktop_pending"
fi
rm -f "$unit"
rm -rf /etc/systemd/system/toppos-kiosk.service.d
if [ "$running" -eq 1 ]; then
	systemctl daemon-reload
	systemctl reset-failed toppos-kiosk.service 2> /dev/null || true
fi

# Program i izdanja, na kraju (dok current postoji, Agent zna da kiosk nije uklonjen); ova skripta poslednja, da prekinuto
# brisanje može da se ponovi.
for entry in "$prefix"/* "$prefix"/.[!.]* "$prefix"/..?*; do
	[ -e "$entry" ] || [ -L "$entry" ] || continue
	case "${entry##*/}" in
		.install.lock|uninstall.sh) continue ;;
	esac
	rm -rf -- "$entry"
done
rm -f -- "$prefix/uninstall.sh"
echo "Kiosk je uklonjen. Ostali su /etc/toppos-kiosk, /var/lib/toppos-kiosk, /var/log/toppos-kiosk i korisnik toppos."
