#!/bin/sh
# preseed/late_command (preseed.cfg; okruženje instalera, busybox sh): posle osnovnog sistema instalira pakete kioska iz
# lokalnog repozitorijuma sa ISO-a (bez mreže) i sam kiosk (.deb izdanja, bez konfiguracije mašine i bez boot-a u kiosk —
# to radi podesi-kiosk.sh posle prvog boot-a). Na kraju izvori za ažuriranja preko mreže. Sadržaj /cdrom/toppos pravi
# napravi-iso.sh. Ispis ide u /var/log/toppos-instalacija.log na instaliranom sistemu.
set -e

src=/cdrom/toppos
log=/target/var/log/toppos-instalacija.log
exec >> "$log" 2>&1
echo "=== $(date) toppos-late.sh"

codename=$(cat "$src/izdanje")
repo=/var/lib/toppos-offline
setup=/var/lib/toppos-instalacija

# Lokalni repozitorijum je jedini izvor za ovu instalaciju (APT_CONFIG): bez mreže i bez cdrom izvora instalera.
# trusted=yes: paketi su pri pravljenju ISO-a preuzeti preko apt-a uz proveru potpisa Debian arhive.
mkdir -p "/target$repo" "/target$setup"
cp -a "$src/repo/." "/target$repo/"
echo "deb [trusted=yes] file:$repo ./" > "/target$setup/offline.list"
cat > "/target$setup/apt.conf" << EOF
Dir::Etc::sourcelist "$setup/offline.list";
Dir::Etc::sourceparts "-";
APT::Get::List-Cleanup "false";
EOF
offline="env APT_CONFIG=$setup/apt.conf DEBIAN_FRONTEND=noninteractive"

in-target $offline apt-get update
# Osnovni sistem na verzije iz repozitorijuma (ažuriranja posle izdanja netinst-a), da novi paketi ne traže drugačiju
# verziju već instaliranih (npr. udev i libsystemd-shared).
in-target $offline apt-get -y dist-upgrade
# shellcheck disable=SC2046
in-target $offline apt-get install -y --no-install-recommends $(cat "$src/dodatni-paketi.txt")
# .NET runtime (dodatni-paketi.txt, Microsoft paket) mora biti tamo gde ga program traži (/usr/share/dotnet).
ls -d /target/usr/share/dotnet/shared/Microsoft.NETCore.App/10.* > /dev/null 2>&1 \
	|| { echo ".NET runtime 10 nije instaliran u /usr/share/dotnet."; exit 1; }

# Kiosk: .deb izdanja, kao nadogradnja kroz portal (dpkg zna paket i verziju od prve instalacije). Zavisnosti rešava apt
# iz lokalnog repozitorijuma, a postinst instalira izdanje (install.sh --deb). postinst neuspeh install.sh-a samo
# ispiše, pa se ishod proverava ovde: current mora da pokazuje na izdanje iz paketa. current je apsolutan link
# (/opt/toppos-kiosk/releases/...), pa se čita u chroot-u: kroz /target bi pokazivao na fajl instalera.
echo "Kiosk $(cat "$src/verzija-kioska")"
cp "$src/toppos-kiosk.deb" "/target$setup/toppos-kiosk.deb"
in-target $offline apt-get install -y --no-install-recommends "$setup/toppos-kiosk.deb"
rm -f "/target$setup/toppos-kiosk.deb"
[ "$(chroot /target cat /opt/toppos-kiosk/current/paketomat.ver 2> /dev/null)" = "$(cat "$src/verzija-kioska")" ] \
	|| { echo "Kiosk nije instaliran: /opt/toppos-kiosk/current nije izdanje $(cat "$src/verzija-kioska")."; exit 1; }

# Agent (samo ISO napravljen sa --agent): isti koraci kao prva instalacija iz portala, bez mreže. Kopija paketa u
# update/installed.deb je obavezna (agent bez nje odbija samonadogradnju). postinst u chroot-u samo uključuje servis;
# agent prvi put startuje na prvom boot-u, na pravom hardveru. Oznaka prvi-boot: agent traži kod za upis i pokazuje ga
# na tty1 dok operater ne odobri mašinu u portalu (ODL-067 u ServiceAgent-u).
if [ -f "$src/agent/paketomat-agent.deb" ]; then
	echo "Agent $(cat "$src/agent/verzija")"
	agent_state=/var/lib/paketomat-agent
	mkdir -p "/target$agent_state/update"
	chmod 0700 "/target$agent_state" "/target$agent_state/update"
	cp "$src/agent/paketomat-agent.deb" "/target$agent_state/update/installed.deb"
	chmod 0600 "/target$agent_state/update/installed.deb"
	in-target $offline apt-get install -y --no-install-recommends "$agent_state/update/installed.deb"
	: > "/target$agent_state/prvi-boot"
fi

# RustDesk (samo ISO napravljen sa --rustdesk): paket sa zavisnostima iz lokalnog repozitorijuma. postinst paketa
# postavlja servis samo kad je PID 1 systemd, a u instaleru nije, pa se jedinica postavlja ovde, kao u postinst-u.
# Servis se ne uključuje: RustDesk bez podešavanja (server, ključ, lozinka) ne treba da radi; to i sesiju korisnika
# toppos na seat0 radi Agent.
if [ -f "$src/rustdesk/rustdesk.deb" ]; then
	echo "RustDesk $(cat "$src/rustdesk/verzija")"
	cp "$src/rustdesk/rustdesk.deb" "/target$setup/rustdesk.deb"
	in-target $offline apt-get install -y --no-install-recommends "$setup/rustdesk.deb"
	rm -f "/target$setup/rustdesk.deb"
	unit=/usr/lib/systemd/system/rustdesk.service
	if [ ! -f "/target$unit" ]; then
		in-target cp /usr/share/rustdesk/files/systemd/rustdesk.service "$unit"
		in-target sed -i "s|pkill|/usr/bin/pkill|g" "$unit"
	fi
fi

# Servisni pristup (samo ISO napravljen sa --ssh-kljuc ili --servisna-prava): javni ključevi za SSH prijavu servisnog
# korisnika; sudo bez lozinke i čitanje dnevnika (adm, systemd-journal). Za probu flote dok daljinski pristup nije
# pouzdan. Posle paketa: sudo pravi /etc/sudoers.d i visudo.
access=$src/servisni-pristup
if [ -d "$access" ]; then
	service_user=$(cat "$access/korisnik")
	home=$(chroot /target getent passwd "$service_user" | cut -d: -f6)
	[ -n "$home" ] && [ -d "/target$home" ] || { echo "Servisni korisnik $service_user ili njegov home ne postoji."; exit 1; }
	if [ -f "$access/authorized_keys" ]; then
		mkdir -p "/target$home/.ssh"
		cat "$access/authorized_keys" >> "/target$home/.ssh/authorized_keys"
		chmod 0700 "/target$home/.ssh"
		chmod 0600 "/target$home/.ssh/authorized_keys"
		in-target chown -R "$service_user:" "$home/.ssh"
		echo "SSH: $(grep -c . "$access/authorized_keys") ključ(eva) za $service_user"
	fi
	if [ -f "$access/servisna-prava" ]; then
		sudoers=/etc/sudoers.d/toppos-servis
		printf '# TopPos ISO (--servisna-prava): servisni korisnik bez lozinke za sudo.\n%s ALL=(ALL:ALL) NOPASSWD: ALL\n' \
			"$service_user" > "/target$sudoers"
		chmod 0440 "/target$sudoers"
		in-target visudo -cf "$sudoers" || { rm -f "/target$sudoers"; echo "visudo ne prihvata $sudoers."; exit 1; }
		for group in adm systemd-journal; do
			if chroot /target getent group "$group" > /dev/null; then
				in-target usermod --append --groups "$group" "$service_user"
			fi
		done
		echo "Servisna prava za $service_user: sudo bez lozinke, adm, systemd-journal"
	fi
fi

# Izvori za kasnija ažuriranja (mreža) se uključuju tek pri prvom boot-u: završni koraci instalera posle late_command
# (apt-cdrom-setup) pokreću apt-get update nad aktivnim izvorima, a instalacija ne sme da zavisi od mreže.
cat > /target/etc/apt/toppos-izvori.list << EOF
deb http://deb.debian.org/debian $codename main non-free-firmware
deb http://deb.debian.org/debian $codename-updates main non-free-firmware
deb http://security.debian.org/debian-security $codename-security main non-free-firmware
EOF
cat > /target/etc/systemd/system/toppos-apt-izvori.service << 'EOF'
[Unit]
Description=TopPos: izvori za ažuriranja (prvi boot posle instalacije sa ISO-a)
ConditionPathExists=/etc/apt/toppos-izvori.list

[Service]
Type=oneshot
ExecStart=/bin/mv /etc/apt/toppos-izvori.list /etc/apt/sources.list.d/debian.list

[Install]
WantedBy=multi-user.target
EOF
in-target systemctl enable toppos-apt-izvori.service

# Mreža: ako DHCP tokom instalacije nije uspeo (kabl nije bio priključen), instaler upisuje samo loopback. Svaki žičani
# interfejs bez podešavanja dobija DHCP čim se kabl priključi, da SSH za podešavanje radi.
interfaces=/target/etc/network/interfaces
for path in /sys/class/net/*; do
	iface=${path##*/}
	[ -e "$path/device" ] && [ "$(cat "$path/type")" = 1 ] && [ ! -d "$path/wireless" ] || continue
	if ! grep -q "^iface $iface " "$interfaces" 2> /dev/null; then
		printf '\nallow-hotplug %s\niface %s inet dhcp\n' "$iface" "$iface" >> "$interfaces"
		echo "DHCP za $iface (instalacija bez mreže na tom interfejsu)"
	fi
done

rm -rf "/target$repo" "/target$setup"
echo "=== $(date) gotovo"
