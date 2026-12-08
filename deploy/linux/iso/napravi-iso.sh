#!/usr/bin/env bash
# ISO za instalaciju paketomata bez pitanja (doc/deploy-linux.md): zvanični Debian netinst + preseed u initrd-u + lokalni
# repozitorijum sa svim paketima kioska (instalacija ne preuzima ništa) + paket kioska. Jedino pitanje pri instalaciji je
# potvrda brisanja diska. Konfiguracija mašine se daje posle prvog boot-a (podesi-kiosk.sh).
#   deploy/linux/iso/napravi-iso.sh --paket Installer/deb/toppos-kiosk_<verzija>_amd64.deb
#       [--iso <debian-13.x-amd64-netinst.iso>] [--korisnik servis] [--izlaz Installer/iso]
#       [--agent <PaketomatServiceAgent_Setup_<verzija>_linux.zip>] [--ssh-kljuc <fajl.pub>] [--servisna-prava]
#       [--rustdesk <rustdesk-unattended-wayland-<verzija>-x86_64.deb>]
# --agent: potpisan paket ServiceAgent-a (isti ZIP koji ide na portal; potpis se proverava ključem agent-signing.pub kao
# na serveru). Agent se instalira uz kiosk i na prvom boot-u pokazuje kod za upis u flotu na tty1 (ODL-067 u
# ServiceAgent-u). Za --agent jednom i: sudo apt-get install unzip jq. Bez --agent ISO je kao ranije.
# --ssh-kljuc: javni SSH ključ(evi), jedan po redu, u authorized_keys servisnog korisnika (prijava preko SSH-a bez
# lozinke). --servisna-prava: servisni korisnik dobija sudo bez lozinke (/etc/sudoers.d/toppos-servis) i čita dnevnike
# (grupe adm i systemd-journal). Obe su za probu flote dok daljinski pristup nije pouzdan; bez njih ISO je kao ranije.
# --rustdesk: paket RustDesk-a sa GitHub-a (github.com/rustdesk/rustdesk/releases), samo izdanje čiji je SHA256 u
# rustdesk.sha256. Instalira se sa zavisnostima iz lokalnog repozitorijuma; servis se postavlja, ali ne uključuje —
# podešavanje (server, ključ, lozinka) i sesiju korisnika toppos na seat0 radi Agent.
# Radi na Linuxu (Debian/Ubuntu, i WSL) kao običan korisnik. Jednom: sudo apt-get install xorriso cpio debian-archive-keyring
# Lozinka servisnog korisnika se kuca pri pravljenju (ili TOPPOS_ISO_LOZINKA_HES = heš iz `openssl passwd -6`); u ISO ide
# samo heš. ISO zato nije za javno deljenje i ostaje van git-a (Installer/).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../.." && pwd)

version=13
codename=trixie
arch=amd64
# Debian CD signing key (potpisuje SHA256SUMS zvaničnih ISO-a), https://www.debian.org/CD/verify
cd_key=DF9B9C49EAA9298432589D76DA87E80D6294BE9B
mirror=https://cdimage.debian.org/debian-cd/current/$arch/iso-cd
keyring=/usr/share/keyrings/debian-archive-keyring.gpg
# .NET runtime (dodatni-paketi.txt) nije u Debian arhivi: Microsoft-ov repozitorijum, potpisan ključem microsoft-2025
# (https://packages.microsoft.com/keys/microsoft-2025.asc; otisak proveren 8.12.2026 nad InRelease za trixie).
ms_repo=https://packages.microsoft.com/debian/$version/prod
ms_key=AA86F75E427A19DD33346403EE4D7792F748182B

say() { printf '\n=== %s\n' "$*"; }
die() { printf '\nGREŠKA: %s\n' "$*" >&2; exit 1; }

package=
iso=
user=servis
out_dir="$root/Installer/iso"
agent_zip=
ssh_key_file=
service_rights=0
rustdesk_deb=
while [ $# -gt 0 ]; do
	case "$1" in
		--paket) package="$2"; shift 2 ;;
		--agent) agent_zip="$2"; shift 2 ;;
		--rustdesk) rustdesk_deb="$2"; shift 2 ;;
		--ssh-kljuc) ssh_key_file="$2"; shift 2 ;;
		--servisna-prava) service_rights=1; shift ;;
		--iso) iso="$2"; shift 2 ;;
		--korisnik) user="$2"; shift 2 ;;
		--izlaz) out_dir="$2"; shift 2 ;;
		*) die "Nepoznat argument: $1" ;;
	esac
done

[ "$(uname -s)" = Linux ] || die "Pokrenuti na Linuxu (npr. WSL: wsl -- bash deploy/linux/iso/napravi-iso.sh ...)."
for tool in xorriso cpio gzip curl gpg gpgv apt-get apt-cache dpkg-scanpackages dpkg-deb dpkg openssl md5sum sha256sum; do
	command -v "$tool" > /dev/null || die "Nema alata $tool. Jednom: sudo apt-get install xorriso cpio dpkg-dev curl gpg openssl"
done
[ -f "$keyring" ] || die "Nema $keyring. Jednom: sudo apt-get install debian-archive-keyring"
if [ -n "$agent_zip" ]; then
	for tool in unzip jq stat; do
		command -v "$tool" > /dev/null || die "Za --agent nema alata $tool. Jednom: sudo apt-get install unzip jq"
	done
	[ -f "$agent_zip" ] || die "--agent: nema $agent_zip."
	agent_zip=$(cd "$(dirname "$agent_zip")" && pwd)/$(basename "$agent_zip")
fi
if [ -n "$rustdesk_deb" ]; then
	[ -f "$rustdesk_deb" ] || die "--rustdesk: nema $rustdesk_deb."
	rustdesk_deb=$(cd "$(dirname "$rustdesk_deb")" && pwd)/$(basename "$rustdesk_deb")
fi
[ -n "$package" ] && [ -f "$package" ] || die "--paket: .deb kioska iz izdanja (TopPos.Release: Installer/deb/toppos-kiosk_<verzija>_amd64.deb)."
package=$(cd "$(dirname "$package")" && pwd)/$(basename "$package")
[[ "$(basename "$package")" =~ ^toppos-kiosk_([A-Za-z0-9.+~-]+)_amd64\.deb$ ]] \
	|| die "--paket: očekuje se toppos-kiosk_<verzija>_amd64.deb (ISO je za amd64)."
label=${BASH_REMATCH[1]}
[[ "$user" =~ ^[a-z][a-z0-9-]{0,30}$ ]] || die "--korisnik: mala slova, cifre i crtica."
case "$user" in
	root|toppos) die "--korisnik: $user je rezervisan." ;;
esac

# ─── SSH ključ servisnog korisnika (--ssh-kljuc) ─────────────────────────────────────────────────────────────────────
# Samo javni ključevi, bez opcija authorized_keys (from=, command=...): red po red tip, ključ u base64 i komentar.
ssh_keys=
if [ -n "$ssh_key_file" ]; then
	[ -f "$ssh_key_file" ] || die "--ssh-kljuc: nema $ssh_key_file."
	! grep -q 'PRIVATE KEY' "$ssh_key_file" || die "--ssh-kljuc: $ssh_key_file je privatni ključ; treba javni (.pub)."
	ssh_keys=$(tr -d '\r' < "$ssh_key_file" | grep -v -e '^[[:space:]]*$' -e '^#' || true)
	[ -n "$ssh_keys" ] || die "--ssh-kljuc: u $ssh_key_file nema ključa."
	key_re='^(ssh-ed25519|ssh-rsa|ecdsa-sha2-nistp(256|384|521)|sk-ssh-ed25519@openssh\.com|sk-ecdsa-sha2-nistp256@openssh\.com) [A-Za-z0-9+/]+={0,2}( [^[:cntrl:]]*)?$'
	while IFS= read -r key; do
		[[ "$key" =~ $key_re ]] || die "--ssh-kljuc: red nije javni SSH ključ: ${key:0:40}..."
	done <<< "$ssh_keys"
	if command -v ssh-keygen > /dev/null; then
		printf '%s\n' "$ssh_keys" | ssh-keygen -l -f - > /dev/null 2>&1 || die "--ssh-kljuc: ssh-keygen ne prihvata ključ iz $ssh_key_file."
	fi
fi

mkdir -p "$out_dir"
out_dir=$(cd "$out_dir" && pwd)
out="$out_dir/toppos-paketomat-debian$version-$label.iso"

cache="${XDG_CACHE_HOME:-$HOME/.cache}/toppos-iso"
mkdir -p "$cache"
work=$(mktemp -d "$cache/rad-XXXXXX")
trap 'rm -rf "$work"' EXIT

# ─── Lozinka servisnog korisnika (samo heš) ──────────────────────────────────────────────────────────────────────────
hash=${TOPPOS_ISO_LOZINKA_HES:-}
if [ -z "$hash" ]; then
	printf 'Lozinka korisnika %s na paketomatu: ' "$user"
	read -r -s password
	echo
	printf 'Ponovo: '
	read -r -s again
	echo
	[ -n "$password" ] || die "Prazna lozinka."
	[ "$password" = "$again" ] || die "Lozinke se ne poklapaju."
	hash=$(printf '%s' "$password" | openssl passwd -6 -stdin)
	unset password again
fi
# SHA-512 crypt kao iz `openssl passwd -6`: $6$[rounds=N$]so$ + sažetak od 86 znakova. Nepotpun heš bi ostavio uređaj bez
# servisne prijave (root je zaključan).
[[ "$hash" =~ ^\$6\$(rounds=[0-9]+\$)?[./0-9A-Za-z]{1,16}\$[./0-9A-Za-z]{86}$ ]] \
	|| die "Heš lozinke nije potpun SHA-512 crypt (openssl passwd -6)."

# ─── Paket kioska (.deb izdanja): zavisnosti (paketi.txt i ICU) su u Depends, postinst poziva install.sh --deb ────────
say "Paket kioska $label"
[ "$(head -c 7 "$package")" = '!<arch>' ] || die "--paket: nije ispravan .deb."
[ "$(dpkg-deb -f "$package" Package)" = toppos-kiosk ] && [ "$(dpkg-deb -f "$package" Version)" = "$label" ] \
	&& [ "$(dpkg-deb -f "$package" Architecture)" = "$arch" ] \
	|| die "--paket: .deb nije toppos-kiosk $label za $arch."
dpkg-deb -I "$package" postinst 2> /dev/null | grep -q 'install.sh --deb' || die "--paket: postinst ne poziva install.sh --deb."

# ─── Agent (--agent): ista provera kao na serveru (ServiceAgent, InstallerPackageVerifier) ─────────────────────────────
# Potpisan manifest (release-info.json + release-info.sig), pa svaki fajl u ZIP-u sa spiska, iste veličine i SHA256.
if [ -n "$agent_zip" ]; then
	say "Agent $(basename "$agent_zip")"
	agent_key="$here/agent-signing.pub"
	[ -f "$agent_key" ] || die "Nema $agent_key (javni ključ izdanja agenta)."
	agent_dir="$work/agent"
	mkdir "$agent_dir"
	entries=$(unzip -Z1 "$agent_zip") || die "--agent: ZIP se ne čita."
	# Ravna imena bez duplikata: raspakivanje ne izlazi iz foldera i ne gazi proveren fajl neproverenim.
	while IFS= read -r entry; do
		[[ "$entry" =~ ^[A-Za-z0-9][A-Za-z0-9._+-]*$ ]] || die "--agent: nedozvoljeno ime u ZIP-u: $entry"
	done <<< "$entries"
	[ -z "$(printf '%s\n' "$entries" | sort | uniq -di)" ] || die "--agent: dupla stavka u ZIP-u."
	unzip -q "$agent_zip" release-info.json release-info.sig -d "$agent_dir" \
		|| die "--agent: u ZIP-u nema release-info.json i release-info.sig (potpisan manifest)."
	manifest="$agent_dir/release-info.json"
	# RSA-SHA256 (PKCS#1 v1.5) nad prefiksom i tačnim bajtovima manifesta, pre nego što se ijedno polje uzme u obzir.
	{ printf 'Paketomat package manifest v1\n'; cat "$manifest"; } > "$agent_dir/potpisano"
	openssl dgst -sha256 -verify "$agent_key" -signature "$agent_dir/release-info.sig" "$agent_dir/potpisano" > /dev/null \
		|| die "--agent: potpis manifesta nije ispravan."
	[ "$(jq -r '.product' "$manifest")" = "Paketomat ServiceAgent" ] || die "--agent: paket nije ServiceAgent."
	[ "$(jq -r '.platform' "$manifest")" = linux ] || die "--agent: paket nije za Linux."
	[ "$(jq -r '.install.type' "$manifest")" = deb ] || die "--agent: paket nije .deb."
	agent_version=$(jq -r '.version' "$manifest")
	[[ "$agent_version" =~ ^[0-9]+(\.[0-9]+){1,3}$ ]] || die "--agent: neispravna verzija '$agent_version'."
	declared=$(jq -r '.files[].fileName' "$manifest" | sort)
	present=$(printf '%s\n' "$entries" | grep -vxE 'release-info\.(json|sig)' | sort)
	[ -n "$declared" ] && [ "$declared" = "$present" ] || die "--agent: fajlovi u ZIP-u se ne poklapaju sa manifestom."
	while IFS= read -r name; do
		unzip -q "$agent_zip" "$name" -d "$agent_dir"
		size=$(jq -r --arg n "$name" '.files[] | select(.fileName == $n) | .size' "$manifest")
		sum=$(jq -r --arg n "$name" '.files[] | select(.fileName == $n) | .hash' "$manifest")
		[ "$(stat -c %s "$agent_dir/$name")" = "$size" ] || die "--agent: veličina fajla $name ne odgovara manifestu."
		[ "$(sha256sum "$agent_dir/$name" | cut -d' ' -f1)" = "${sum,,}" ] || die "--agent: SHA256 fajla $name ne odgovara manifestu."
	done <<< "$declared"
	agent_deb="$agent_dir/$(jq -r '.installer.fileName' "$manifest")"
	[[ "$agent_deb" == *.deb ]] && [ -f "$agent_deb" ] || die "--agent: instaler iz manifesta nije .deb sa spiska."
	[ "$(head -c 7 "$agent_deb")" = '!<arch>' ] || die "--agent: instaler nije ispravan .deb."
	[ "$(dpkg-deb -f "$agent_deb" Package)" = paketomat-agent ] && [ "$(dpkg-deb -f "$agent_deb" Version)" = "$agent_version" ] \
		&& [ "$(dpkg-deb -f "$agent_deb" Architecture)" = "$arch" ] \
		|| die "--agent: .deb nije paketomat-agent $agent_version za $arch."
	echo "Agent $agent_version: potpis manifesta i SHA256 u redu."
	out="$out_dir/toppos-paketomat-debian$version-$label-agent$agent_version.iso"
fi

# ─── RustDesk (--rustdesk): samo izdanje sa spiska rustdesk.sha256 ──────────────────────────────────────────────────
# GitHub izdanje nema potpis koji bi se ovde proverio, pa je dozvoljen samo tačno taj fajl (SHA256 iz izdanja, upisan u
# git). Novo izdanje RustDesk-a = nov red u rustdesk.sha256. Provera, zavisnosti i ISO idu nad istom kopijom u $work, da
# se između provere i pakovanja ne pročita drugi sadržaj.
if [ -n "$rustdesk_deb" ]; then
	rustdesk_name=$(basename "$rustdesk_deb")
	say "RustDesk $rustdesk_name"
	cp "$rustdesk_deb" "$work/rustdesk.deb"
	rustdesk_deb="$work/rustdesk.deb"
	rustdesk_sum=$(sha256sum "$rustdesk_deb" | cut -d' ' -f1)
	grep -v '^#' "$here/rustdesk.sha256" | awk -v s="$rustdesk_sum" -v n="$rustdesk_name" '$1 == s && $2 == n { f = 1 } END { exit !f }' \
		|| die "--rustdesk: $rustdesk_name (SHA256 $rustdesk_sum) nije na spisku $here/rustdesk.sha256."
	[ "$(head -c 7 "$rustdesk_deb")" = '!<arch>' ] || die "--rustdesk: nije ispravan .deb."
	rustdesk_package=$(dpkg-deb -f "$rustdesk_deb" Package)
	rustdesk_version=$(dpkg-deb -f "$rustdesk_deb" Version)
	[[ "$rustdesk_package" =~ ^rustdesk(-unattended-wayland)?$ ]] && [ "$(dpkg-deb -f "$rustdesk_deb" Architecture)" = "$arch" ] \
		&& [[ "$rustdesk_version" =~ ^[0-9]+(\.[0-9]+){1,3}$ ]] \
		|| die "--rustdesk: .deb nije RustDesk za $arch."
	echo "RustDesk $rustdesk_package $rustdesk_version: SHA256 sa spiska."
	out="${out%.iso}-rustdesk$rustdesk_version.iso"
fi
# Servisni pristup (SSH ključ, sudo bez lozinke) se vidi u imenu: takav ISO ne prepisuje običan i ne zamenjuje se s njim.
if [ -n "$ssh_keys" ] || [ "$service_rights" = 1 ]; then
	out="${out%.iso}-servis.iso"
fi

# ─── Zvanični netinst ISO, proveren potpisom Debian CD ključa (i kad je dat sa --iso) ────────────────────────────────
# Aktuelno izdanje je u debian-cd/current, ranija tačkasta izdanja u cdimage/archive/<verzija>.
gnupg="$work/gnupg"
mkdir -m 700 "$gnupg"
curl -fsSL -o "$work/cd-key.asc" "https://keyring.debian.org/pks/lookup?op=get&search=0x$cd_key"
gpg --homedir "$gnupg" --quiet --import "$work/cd-key.asc" 2> /dev/null
gpg --homedir "$gnupg" --with-colons --fingerprint "$cd_key" | grep -q "^fpr:::::::::$cd_key:" \
	|| die "Preuzeti ključ nije Debian CD ključ $cd_key."
gpg --homedir "$gnupg" --export "$cd_key" > "$work/cd-key.gpg"
# signed_sums <url foldera>: SHA256SUMS sa ispravnim potpisom u $work/SHA256SUMS.
signed_sums() {
	curl -fsSL -o "$work/SHA256SUMS" "$1/SHA256SUMS" && curl -fsSL -o "$work/SHA256SUMS.sign" "$1/SHA256SUMS.sign" \
		|| return 1
	gpgv --keyring "$work/cd-key.gpg" "$work/SHA256SUMS.sign" "$work/SHA256SUMS" 2> /dev/null \
		|| die "Potpis SHA256SUMS ($1) nije ispravan."
}
if [ -z "$iso" ]; then
	say "Debian $version netinst ($mirror)"
	signed_sums "$mirror" || die "SHA256SUMS nije dostupan ($mirror)."
	name=$(grep -oE "debian-$version\.[0-9.]+-$arch-netinst\.iso" "$work/SHA256SUMS" | head -n 1)
	[ -n "$name" ] || die "Na $mirror nema Debian $version netinst ISO-a (novije izdanje?) — dati ga sa --iso."
	iso="$cache/$name"
	source_url=$mirror
else
	[ -f "$iso" ] || die "Nema $iso."
	name=$(basename "$iso")
	[[ "$name" =~ ^debian-($version\.[0-9.]+)-$arch-netinst\.iso$ ]] \
		|| die "--iso: očekuje se zvanični debian-$version.x-$arch-netinst.iso (ime fajla kao na debian.org)."
	say "Provera $name"
	source_url=$mirror
	if ! signed_sums "$mirror" || ! grep -q "  $name\$" "$work/SHA256SUMS"; then
		source_url="https://cdimage.debian.org/cdimage/archive/${BASH_REMATCH[1]}/$arch/iso-cd"
		signed_sums "$source_url" || die "SHA256SUMS za $name nije nađen ni u arhivi ($source_url)."
	fi
fi
expected=$(awk -v n="$name" '$2 == n { print $1 }' "$work/SHA256SUMS")
[ -n "$expected" ] || die "$name nije u potpisanom SHA256SUMS ($source_url)."
if [ ! -f "$iso" ] || [ "$(sha256sum "$iso" | cut -d' ' -f1)" != "$expected" ]; then
	[ "$iso" = "$cache/$name" ] || die "SHA256 za $iso se ne poklapa sa potpisanim ($source_url)."
	curl -fL --progress-bar -o "$iso.part" "$source_url/$name"
	mv "$iso.part" "$iso"
fi
[ "$(sha256sum "$iso" | cut -d' ' -f1)" = "$expected" ] || die "SHA256 za $name se ne poklapa."
echo "$name: SHA256 i potpis u redu."

# Korisničko ime koje instaler odbija (reserved-usernames iz user-setup-udeb ovog netinst-a, npr. admin) bi tražilo
# dodatno pitanje pri svakoj instalaciji.
mkdir "$work/user-setup"
xorriso -osirrox on -indev "$iso" -extract /pool/main/u/user-setup "$work/user-setup" 2> /dev/null || true
udeb=$(ls "$work"/user-setup/user-setup-udeb_*.udeb 2> /dev/null | head -n 1)
[ -n "$udeb" ] || die "U ISO-u nema user-setup-udeb (provera korisničkog imena)."
dpkg-deb -x "$udeb" "$work/user-setup/x"
reserved=$(find "$work/user-setup/x" -name reserved-usernames | head -n 1)
[ -n "$reserved" ] || die "U user-setup-udeb nema reserved-usernames."
if grep -v '^#' "$reserved" | grep -qx "$user"; then
	die "--korisnik: $user je rezervisano ime u Debian instaleru."
fi

# ─── Lokalni repozitorijum: paketi kioska i sistema sa svim zavisnostima ─────────────────────────────────────────────
# apt sa sopstvenim folderima (ne dira sistem na kome se pravi ISO, ne treba root); paketi su provereni potpisom arhive.
say "Lokalni repozitorijum (Debian $codename)"
apt_dir="$cache/apt-$codename"
mkdir -p "$apt_dir/lists/partial" "$apt_dir/archives/partial" "$apt_dir/apt.conf.d" "$apt_dir/prazno"
: > "$apt_dir/status"
# Microsoft ključ: samo ključ sa zakucanim otiskom (preuzet fajl može da nosi i druge), kao Debian CD ključ.
curl -fsSL -o "$work/ms-key.asc" https://packages.microsoft.com/keys/microsoft-2025.asc
gpg --homedir "$gnupg" --quiet --import "$work/ms-key.asc" 2> /dev/null
gpg --homedir "$gnupg" --with-colons --fingerprint "$ms_key" | grep -q "^fpr:::::::::$ms_key:" \
	|| die "Preuzeti ključ nije Microsoft ključ $ms_key."
gpg --homedir "$gnupg" --export "$ms_key" > "$apt_dir/microsoft.gpg"
cat > "$apt_dir/sources.list" << EOF
deb [signed-by=$keyring] https://deb.debian.org/debian $codename main non-free-firmware
deb [signed-by=$keyring] https://deb.debian.org/debian $codename-updates main non-free-firmware
deb [signed-by=$keyring] https://security.debian.org/debian-security $codename-security main non-free-firmware
deb [signed-by=$apt_dir/microsoft.gpg] $ms_repo $codename main
EOF
# Iz Microsoft-ovog repozitorijuma samo ono čega Debian nema (dotnet-*): niži prioritet, pa paket koji je i u Debianu
# (npr. biblioteka) uvek dolazi iz Debiana, i kad Microsoft ima noviju verziju.
cat > "$apt_dir/preferences" << EOF
Package: *
Pin: origin "packages.microsoft.com"
Pin-Priority: 100
EOF
cat > "$apt_dir/apt.conf" << EOF
Dir::State "$apt_dir";
Dir::State::lists "$apt_dir/lists";
Dir::State::status "$apt_dir/status";
Dir::Cache "$apt_dir";
Dir::Cache::archives "$apt_dir/archives";
Dir::Etc::main "/dev/null";
Dir::Etc::parts "$apt_dir/apt.conf.d";
Dir::Etc::sourcelist "$apt_dir/sources.list";
Dir::Etc::sourceparts "$apt_dir/prazno";
Dir::Etc::preferences "$apt_dir/preferences";
Dir::Etc::preferencesparts "$apt_dir/prazno";
Dir::Etc::trustedparts "$apt_dir/prazno";
APT::Architecture "$arch";
APT::Architectures { "$arch"; };
Acquire::Languages "none";
Debug::NoLocking "true";
EOF
export APT_CONFIG="$apt_dir/apt.conf"
apt-get -qq update

wanted="$(grep -v '^#' "$here/dodatni-paketi.txt" | xargs)"
# Zavisnosti paketa van arhive (Depends iz .deb-a kioska, agenta i RustDesk-a): od alternativa ulazi prva koju arhiva ima (npr.
# libssl3t64, ne libssl3), i to u verziji koja zadovoljava ograničenje (npr. „(>= 2.36)") — inače bi ISO nastao, a
# instalacija na mašini pala.
add_depends() {	# <.deb> <opis za grešku>
	local version_limit='\(([<>=]+)[[:space:]]*([^[:space:])]+)\)' group groups alternative alternatives dep available pick
	IFS=',' read -ra groups <<< "$(dpkg-deb -f "$1" Depends)"
	for group in "${groups[@]}"; do
		pick=
		IFS='|' read -ra alternatives <<< "$group"
		for alternative in "${alternatives[@]}"; do
			dep=$(printf '%s' "${alternative%%(*}" | xargs)
			available=$(apt-cache show --no-all-versions "$dep" 2> /dev/null | awk '/^Version:/ { print $2; exit }') || true
			[ -n "$available" ] || continue
			if [[ "$alternative" =~ $version_limit ]] \
				&& ! dpkg --compare-versions "$available" "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"; then
				continue
			fi
			pick=$dep
			break
		done
		[ -n "$pick" ] || die "Zavisnost $2 '$(printf '%s' "$group" | xargs)' nije u arhivi $codename (ili nije u traženoj verziji)."
		wanted+=" $pick"
	done
}
add_depends "$package" kioska
[ -z "$agent_zip" ] || add_depends "$agent_deb" agenta
[ -z "$rustdesk_deb" ] || add_depends "$rustdesk_deb" RustDesk-a
echo "Traženi paketi: $wanted"
# Osnovni sistem (prioriteti required i important, koje instaler postavlja sa netinst-a) ide u repozitorijum u aktuelnim
# verzijama: toppos-late.sh ga prvo nadogradi (dist-upgrade), pa novi paketi ne traže verziju koje nema (npr. udev uz
# noviji libsystemd-shared). Samo iz Debian spiskova: Microsoft-ov repozitorijum ima i pakete sa „Priority: required“
# (npr. aznfs), koji nisu deo sistema.
debian_lists=$(find "$apt_dir/lists" -maxdepth 1 -type f -name '*_Packages' ! -name 'packages.microsoft.com_*')
[ -n "$debian_lists" ] || die "Nema spiskova paketa Debian arhive u $apt_dir/lists."
# shellcheck disable=SC2086
base=$(cat $debian_lists | awk '/^Package:/ { p = $2 } /^Priority: (required|important)$/ { print p }' | sort -u | xargs)
# Zatvorenje zavisnosti (Depends i Pre-Depends, bez Recommends); višak ne smeta. Čisto virtuelni paketi se izostavljaju
# (njihovi davaoci su u spisku).
# shellcheck disable=SC2086
closure=$(apt-cache depends --recurse --no-recommends --no-suggests --no-conflicts --no-breaks --no-replaces \
	--no-enhances $wanted $base | grep -E '^[a-z0-9]' | sort -u)
debs=()
for p in $closure; do
	if apt-cache show --no-all-versions "$p" > /dev/null 2>&1; then
		debs+=("$p")
	fi
done
echo "Paketa sa zavisnostima: ${#debs[@]}"

stage="$work/iso"
mkdir -p "$stage/toppos/repo"
(cd "$stage/toppos/repo" && apt-get -qq download "${debs[@]}")
(cd "$stage/toppos/repo" && dpkg-scanpackages --multiversion . /dev/null 2> /dev/null | gzip -9 > Packages.gz)
echo "Repozitorijum: $(du -sh "$stage/toppos/repo" | cut -f1)"

# Servisni korisnik ne sme biti nalog ili grupa koju sistem već ima ili pravi (base-passwd, sysusers.d paketa iz
# repozitorijuma, npr. systemd-network): instaler bi nastavio sa postojećim nalogom bez prijave, a root je zaključan.
system_names=$(for deb in "$stage"/toppos/repo/*.deb; do
	dpkg-deb --fsys-tarfile "$deb" | tar -xOf - --wildcards './usr/lib/sysusers.d/*' \
		'./usr/share/base-passwd/passwd.master' './usr/share/base-passwd/group.master' 2> /dev/null || true
done | awk '$1 ~ /^[ugm]!?$/ { print $2; next } /^[^#].*:/ { split($0, f, ":"); print f[1] }' | sort -u)
[ -n "$system_names" ] || die "Spisak sistemskih naloga (base-passwd, sysusers.d) nije pročitan."
if printf '%s\n' "$system_names" | grep -qx "$user"; then
	die "--korisnik: $user je sistemski nalog ili grupa na Debianu."
fi
unset APT_CONFIG

cp "$package" "$stage/toppos/toppos-kiosk.deb"
echo "$label" > "$stage/toppos/verzija-kioska"
# Agent: toppos-late.sh ga instalira samo ako je ovde.
if [ -n "$agent_zip" ]; then
	mkdir "$stage/toppos/agent"
	cp "$agent_deb" "$stage/toppos/agent/paketomat-agent.deb"
	echo "$agent_version" > "$stage/toppos/agent/verzija"
fi
# RustDesk: toppos-late.sh ga instalira samo ako je ovde.
if [ -n "$rustdesk_deb" ]; then
	mkdir "$stage/toppos/rustdesk"
	cp "$rustdesk_deb" "$stage/toppos/rustdesk/rustdesk.deb"
	echo "$rustdesk_package $rustdesk_version" > "$stage/toppos/rustdesk/verzija"
fi
# Servisni pristup: toppos-late.sh ga primenjuje samo ako je ovde.
if [ -n "$ssh_keys" ] || [ "$service_rights" = 1 ]; then
	mkdir "$stage/toppos/servisni-pristup"
	echo "$user" > "$stage/toppos/servisni-pristup/korisnik"
	[ -z "$ssh_keys" ] || printf '%s\n' "$ssh_keys" > "$stage/toppos/servisni-pristup/authorized_keys"
	[ "$service_rights" = 0 ] || : > "$stage/toppos/servisni-pristup/servisna-prava"
fi
grep -v '^#' "$here/dodatni-paketi.txt" > "$stage/toppos/dodatni-paketi.txt"
echo "$codename" > "$stage/toppos/izdanje"
# ID izrade, isti u initrd-u i na ISO-u: toppos-early.sh proverava da je montiran baš ovaj ISO.
build_id="$label-$(date -u +%Y%m%d%H%M%S)-$RANDOM"
echo "$build_id" > "$stage/toppos/id"

# ─── Preseed u initrd, meni bez čekanja ──────────────────────────────────────────────────────────────────────────────
say "Instaler"
xorriso -osirrox on -indev "$iso" \
	-extract /install.amd/initrd.gz "$work/initrd.gz" \
	-extract /md5sum.txt "$work/md5sum.txt" 2> /dev/null
[ -f "$work/initrd.gz" ] || die "U ISO-u nema /install.amd/initrd.gz (nije Debian netinst?)."
bios=0
if xorriso -indev "$iso" -find /isolinux/isolinux.cfg 2> /dev/null | grep -q isolinux.cfg; then
	bios=1
fi
chmod u+w "$work"/initrd.gz "$work"/md5sum.txt

mkdir "$work/initrd-dodatak"
preseed=$(cat "$here/preseed.cfg")
preseed=${preseed//@KORISNIK@/$user}
preseed=${preseed//@LOZINKA_HES@/$hash}
printf '%s\n' "$preseed" > "$work/initrd-dodatak/preseed.cfg"
cp "$here/toppos-early.sh" "$here/toppos-late.sh" "$work/initrd-dodatak/"
echo "$build_id" > "$work/initrd-dodatak/toppos-id"
gunzip "$work/initrd.gz"
(cd "$work/initrd-dodatak" && printf '%s\n' preseed.cfg toppos-early.sh toppos-late.sh toppos-id \
	| cpio --quiet -H newc -o -A -F "$work/initrd")
gzip -9 "$work/initrd"

# Bez auto=true: preseed je u initrd-u, a auto bi tražio i preseed sa mreže.
boot_args="priority=critical vga=788 --- quiet"
title="TopPos paketomat - automatska instalacija (Debian $version)"
cat > "$work/grub.cfg" << EOF
set default=0
set timeout=0
menuentry '$title' {
	linux /install.amd/vmlinuz $boot_args
	initrd /install.amd/initrd.gz
}
EOF
cat > "$work/isolinux.cfg" << EOF
path
default toppos
prompt 0
timeout 0
label toppos
	menu label $title
	kernel /install.amd/vmlinuz
	append initrd=/install.amd/initrd.gz $boot_args
EOF

# md5sum.txt (provera medija u instaleru) za izmenjene i dodate fajlove.
md5_set() {
	local sum
	sum=$(md5sum "$1" | cut -d' ' -f1)
	grep -v "  \./${2#/}\$" "$work/md5sum.txt" > "$work/md5sum.novo" || true
	printf '%s  ./%s\n' "$sum" "${2#/}" >> "$work/md5sum.novo"
	mv "$work/md5sum.novo" "$work/md5sum.txt"
}
md5_set "$work/initrd.gz" /install.amd/initrd.gz
md5_set "$work/grub.cfg" /boot/grub/grub.cfg
[ "$bios" -eq 1 ] && md5_set "$work/isolinux.cfg" /isolinux/isolinux.cfg
(cd "$stage" && find toppos -type f -print0 | xargs -0 md5sum | sed 's|  toppos/|  ./toppos/|') >> "$work/md5sum.txt"

# ─── ISO: isti boot zapisi (BIOS i UEFI) kao zvanični, izmenjeni i dodati fajlovi ────────────────────────────────────
say "ISO"
maps=(-map "$work/initrd.gz" /install.amd/initrd.gz -map "$work/grub.cfg" /boot/grub/grub.cfg
	-map "$work/md5sum.txt" /md5sum.txt -map "$stage/toppos" /toppos)
[ "$bios" -eq 1 ] && maps+=(-map "$work/isolinux.cfg" /isolinux/isolinux.cfg)
rm -f "$out.part"
xorriso -indev "$iso" -outdev "$out.part" "${maps[@]}" -boot_image any replay 2> "$work/xorriso.log" \
	|| { cat "$work/xorriso.log" >&2; rm -f "$out.part"; die "xorriso nije uspeo."; }
mv "$out.part" "$out"
(cd "$out_dir" && sha256sum "$(basename "$out")" > "$(basename "$out").sha256")

say "Gotovo: $out ($(du -h "$out" | cut -f1))"
[ "$bios" -eq 1 ] || echo "UPOZORENJE: ISO nema isolinux — boot samo preko UEFI-ja."
echo "Korisnik: $user (sudo). U ISO-u je heš lozinke — ne deliti javno."
[ -z "$ssh_keys" ] || echo "SSH: $(printf '%s\n' "$ssh_keys" | wc -l) ključ(eva) u authorized_keys korisnika $user."
[ "$service_rights" = 0 ] || echo "Servisna prava: $user ima sudo bez lozinke i čita dnevnike (adm, systemd-journal)."
[ -z "$agent_zip" ] || echo "Agent $agent_version: na prvom boot-u kod za upis na tty1, odobrava se u portalu (Hosts → Pending)."
[ -z "$rustdesk_deb" ] || echo "RustDesk $rustdesk_version: instaliran, servis rustdesk nije uključen (podešava ga Agent)."
