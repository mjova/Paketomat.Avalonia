#!/usr/bin/env bash
# Linux E2E (odluka korisnika 28.11.2026): virtuelni touchscreen za testove sa pravim pritiskom (Home, dug pritisak) —
# UinputTouchscreen u E2E-u piše u /dev/uinput. Skripta daje pristup tom uređaju korisniku ulogovanom na lokalnu sesiju
# (udev TAG "uaccess", isto kao za zvuk i kameru), bez grupe i bez nove prijave, i učitava modul uinput pri startu.
#
# SAMO za E2E VM: ko ima pristup /dev/uinput, može da ubacuje unos (tastatura, miš, dodir) u sesiju.
#
# Pokretanje kao E2E nalog prijavljen na sesiju VM-a: sudo tools/install-e2e-touch.sh
# Uklanjanje (dodeljeni ACL ostaje na uređaju do restarta):
#   sudo rm /etc/udev/rules.d/60-toppos-e2e-uinput.rules /etc/modules-load.d/toppos-e2e-uinput.conf && sudo reboot
#   posle restarta kao E2E nalog: test -w /dev/uinput || echo "pristup ukinut"
set -euo pipefail

if [ "$(id -u)" -ne 0 ] || [ -z "${SUDO_USER:-}" ] || [ "$SUDO_USER" = root ]; then
	echo "Pokrenuti kao E2E nalog kroz sudo: sudo $0" >&2
	exit 1
fi

rule_file=/etc/udev/rules.d/60-toppos-e2e-uinput.rules	# pre 73-seat-late.rules (tamo uaccess daje ACL)
module_file=/etc/modules-load.d/toppos-e2e-uinput.conf

cat > "$rule_file" <<'EOF'
# TopPos E2E (samo test VM): /dev/uinput za korisnika lokalne sesije — virtuelni touchscreen u E2E testovima.
KERNEL=="uinput", SUBSYSTEM=="misc", OPTIONS+="static_node=uinput", TAG+="uaccess"
EOF
echo uinput > "$module_file"

modprobe uinput
udevadm control --reload-rules
udevadm trigger --name-match=uinput
udevadm settle

ls -l /dev/uinput
# Stvarno pravo upisa za E2E nalog (access(2) poštuje ACL): bez njega bi E2E tiho preskočio testove dodira.
if ! sudo -u "$SUDO_USER" test -w /dev/uinput; then
	echo "Nalog $SUDO_USER nema pravo upisa u /dev/uinput. Da li je prijavljen na lokalnu sesiju VM-a (loginctl list-sessions)?" >&2
	exit 1
fi
echo "Instalirano: $rule_file, $module_file; $SUDO_USER ima pristup /dev/uinput."
