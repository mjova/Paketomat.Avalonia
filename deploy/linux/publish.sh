#!/usr/bin/env bash
# Paket kioska za Linux (doc/info/deploy-linux.md): Release, self-contained, bez trimovanja (Avalonia i Serilog konfiguracija
# koriste refleksiju). Ishod: artifacts/toppos-kiosk-<verzija>-<rid>.tar.gz sa programom i fajlovima za instalaciju.
# Konfiguracija mašine (app-configuration.json) ne ulazi u paket — daje se instalaciji (install.sh --config).
# Upotreba: deploy/linux/publish.sh [--rid linux-x64|linux-arm64] [--version 4.0.0 | --release 4.0.3]
# --release: izdanje (deploy/build-release.ps1) — oznaka je tačno ta verzija (paketomat.ver), bez vremena i commit-a.
# Radi i iz Git Bash-a na Windows-u (prava izvršavanja postavlja install.sh).
set -euo pipefail
cd "$(dirname "$0")/../.."

rid=linux-x64
version=
release=
while [ $# -gt 0 ]; do
	case "$1" in
		--rid) rid="$2"; shift 2 ;;
		--version) version="$2"; shift 2 ;;
		--release) release="$2"; shift 2 ;;
		*) echo "Nepoznat argument: $1" >&2; exit 2 ;;
	esac
done

if ! command -v dotnet > /dev/null; then
	if [ -x "$HOME/.dotnet/dotnet" ]; then
		export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
	else
		echo ".NET SDK (dotnet) nije na PATH-u ni u ~/.dotnet." >&2
		exit 1
	fi
fi

# Oznaka izdanja je i ime foldera na uređaju (install.sh ne prepisuje instalirano izdanje), pa mora biti jedinstvena:
# verzija ili „dev“ + vreme build-a (UTC, do minuta) + commit (+ „-dirty“ uz neupisane izmene). Kiosk je javlja serveru
# kao verziju paketomata, a server prima najviše 32 znaka (InventoryRules.MaxLockerVersionLength u ServiceAgent-u):
# 4.0.0-202611291045-1a2b3c4 je 26, sa -dirty 32.
max_label=32
hash=$(git rev-parse --short=7 HEAD)
dirty=
if [ -n "$(git status --porcelain)" ]; then
	dirty=-dirty
fi
label="${version:-dev}-$(date -u +%Y%m%d%H%M)-$hash$dirty"
if [ -n "$release" ]; then
	if [ -n "$version" ]; then
		echo "--version i --release se ne zadaju zajedno." >&2
		exit 2
	fi
	label=$release
fi
if [ ${#label} -gt $max_label ]; then
	echo "Oznaka izdanja $label ima ${#label} znakova (najviše $max_label): kraća verzija." >&2
	exit 2
fi
# Ime foldera izdanja i red u spisku snimaka Agenta (install.sh proverava isto).
if ! [[ "$label" =~ ^[A-Za-z0-9._-]+$ ]]; then
	echo "Oznaka izdanja $label sme da ima samo [A-Za-z0-9._-]: druga verzija." >&2
	exit 2
fi

name="toppos-kiosk-$label-$rid"
stage="artifacts/$name"
rm -rf "$stage" "artifacts/$name.tar.gz"
mkdir -p "$stage"

dotnet publish src/TopPos.Kiosk.Avalonia/TopPos.Kiosk.Avalonia.csproj -c Release -r "$rid" --self-contained \
	-p:PublishTrimmed=false -o "$stage/app" --disable-build-servers

# Ne sme u paket: podešavanje mašine i razvojni fajlovi (Content uslovi ih u Release-u ne kopiraju, ovo je osigurač).
rm -f "$stage"/app/app-configuration*.json
# serilog.json ide u /etc/toppos-kiosk (ConfigurationDirectory); install.sh ga kopira samo ako ga tamo nema.
mv "$stage/app/serilog.json" "$stage/serilog.json"
# Natpis verzije u logu i zaglavlju (KioskHost čita paketomat.ver uz program), kao v2.
printf '%s\n' "$label" > "$stage/app/paketomat.ver"

cp deploy/linux/install.sh deploy/linux/uninstall.sh deploy/linux/paketi.txt deploy/linux/boot-mode.sh deploy/linux/podesi-kiosk.sh \
	deploy/linux/toppos-kiosk.service "$stage/"
cp deploy/linux/kiosk-session.sh deploy/linux/detect.sh "$stage/app/"
# Providna tema kursora za cage (kiosk-session.sh postavlja XCURSOR_PATH): cage učitava temu „default“ i do prvog ulaska
# pokazivača u prozor kioska (koji ima Cursor="None") crta kursor „default“ u centru ekrana. Xcursor fajl: zaglavlje
# (magic, 16, verzija 1.0, jedna stavka), stavka (slika, nominalna veličina 24, na poziciji 28), slika 1×1 sa providnim
# pikselom (zaglavlje 36, tip, veličina, verzija 1, širina, visina, hotspot 0,0, kašnjenje 0, ARGB 0). Brojevi su LE.
mkdir -p "$stage/app/cursors/default/cursors"
printf '[Icon Theme]\nName=default\nComment=TopPos kiosk: providan kursor\n' > "$stage/app/cursors/default/index.theme"
for cursor in default left_ptr; do
	printf 'Xcur\020\000\000\000\000\000\001\000\001\000\000\000\002\000\375\377\030\000\000\000\034\000\000\000' \
		> "$stage/app/cursors/default/cursors/$cursor"
	printf '\044\000\000\000\002\000\375\377\030\000\000\000\001\000\000\000\001\000\000\000\001\000\000\000' \
		>> "$stage/app/cursors/default/cursors/$cursor"
	printf '\000\000\000\000\000\000\000\000\000\000\000\000\000\000\000\000' >> "$stage/app/cursors/default/cursors/$cursor"
done
# Prava izvršavanja ne zavise od checkout-a (Windows ih ne čuva); install.sh ih ionako postavlja na uređaju.
chmod 755 "$stage/install.sh" "$stage/uninstall.sh" "$stage/boot-mode.sh" "$stage/podesi-kiosk.sh" "$stage/app/kiosk-session.sh" "$stage/app/detect.sh" \
	"$stage/app/TopPos.Kiosk"

tar -C artifacts -czf "artifacts/$name.tar.gz" "$name"
echo "Paket: artifacts/$name.tar.gz"
