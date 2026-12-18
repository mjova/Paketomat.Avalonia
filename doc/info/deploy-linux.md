# Isporuka na Linux (F0b, priprema)

Kiosk radi kao systemd servis `toppos-kiosk`: kiosk kompozitor **cage** na `tty1` (servis pre starta prelazi na njega i
gasi getty tog VT-a), kiosk unutra kroz XWayland (Avalonia na Linuxu crta kroz X11). Ekran i ulaz daje **seatd**. Bez desktopa,
bez prozora i bez prelaska na drugi VT. Podržano: Debian 13 (ciljni sistem paketomata), Debian 12 i Ubuntu 24.04 (apt).

Fajlovi u `deploy/linux/`:
- `publish.sh` — pravi paket;
- `install.sh` — instalacija;
- `boot-mode.sh` — bira šta se diže pri boot-u, kiosk ili desktop;
- `toppos-kiosk.service` — servis;
- `kiosk-session.sh` — glavni proces servisa (cage + kiosk, uredno gašenje);
- `paketi.txt` — paketi koje kiosk traži (`install.sh` i ISO);
- `podesi-kiosk.sh` — podešavanje mašine posle instalacije sa ISO-a;
- `iso/` — ISO za instalaciju bez pitanja (odeljak „Instalacija sa ISO-a“).

## Paket

```
deploy/linux/publish.sh [--rid linux-x64|linux-arm64] [--version 4.0.0]
```

Paket je Release i self-contained (.NET runtime je unutra), bez trimovanja. Ishod je
`artifacts/toppos-kiosk-<oznaka>-<rid>.tar.gz`. Oznaka ima oblik `<verzija ili dev>-<UTC vreme>-<commit>[-dirty]`. Ona je
ujedno ime foldera izdanja na uređaju, pa je jedinstvena za svaki build (vreme do minuta, commit sa 7 znakova). Oznaka se
upisuje u `paketomat.ver` i u zaglavlje loga, a kiosk je javlja serveru kao verziju paketomata, pa ima najviše 32 znaka
(ograničenje servera): `4.0.0-202611291045-1a2b3c4` je 26, sa `-dirty` 32. Duža oznaka (duža `--version`) prekida
`publish.sh`. `app-configuration.json` ne ulazi u paket. Skripta radi na Linuxu i iz Git Bash-a na Windows-u.

## Instalacija

```
tar xzf toppos-kiosk-<oznaka>-linux-x64.tar.gz
cd toppos-kiosk-<oznaka>-linux-x64
sudo ./install.sh --config /putanja/app-configuration.json [--kiosk-boot]
```

| Šta | Gde |
|---|---|
| Program (po izdanju) | `/opt/toppos-kiosk/releases/<oznaka>`, aktivno: link `/opt/toppos-kiosk/current` |
| Konfiguracija (`app-configuration.json`, `serilog.json`) | `/etc/toppos-kiosk` (`ConfigurationDirectory`, root, samo za čitanje) |
| Stanje (`status.lock`, redovi potvrda, dnevnik operacija) | `/var/lib/toppos-kiosk` (`StateDirectory`) |
| Logovi (kiosk, `ECR/`) | `/var/log/toppos-kiosk` (`LogsDirectory`); izlaz procesa u `journalctl -u toppos-kiosk`; kiosk pri pokretanju briše `log-*.txt` i `ECR/*.log` starije od 90 dana (i fajlove prethodnih izdanja) |

`install.sh`:
- instalira zavisnosti iz `paketi.txt` (`cage`, `xwayland`, `seatd`, `kbd` za `chvt`, `procps` za `pgrep`, `libvlc5`, `vlc-plugin-base`,
  `libfontconfig1`, X11 biblioteke koje Avalonia učitava) i `libicuNN`, i uključuje `seatd.service`;
- pravi sistemskog korisnika `toppos` sa grupama `dialout` (serijski uređaji), `audio` (zvuk preko ALSA) i grupom
  seatd-a (`seatd -g`, na Debianu `video`: ekran i touch);
- radi pod bravom `/opt/toppos-kiosk/.install.lock` i posle novog izdanja briše stara (vidi „Izdanja, brava i snimak
  Agenta“ ispod);
- instalirano izdanje ne prepisuje. Novo izdanje kopira u privremeni folder pa ga preimenuje, a `current` menja atomski,
  pa prekinuta instalacija ne ostavlja `current` na nepotpunom izdanju;
- postojeću konfiguraciju ne menja. `app-configuration.json` upisuje samo uz `--config` (prava 640, grupa `toppos`: u
  njoj su lozinke i ključevi POS-a), a `serilog.json` samo ako ga nema. **Nepodešen paketomat** — nema
  `app-configuration.json` (instalacija sa ISO-a) ili je `Locker.LockerId` prazan (šablon pre prave konfiguracije sa
  portala; ostale sekcije ne moraju postojati): kiosk javi „Konfiguracija nije spremna“ u logu (fajl
  `log-nepodesen-…`) i na ekranu i čeka, bez uređaja, servera, kanala ka Agentu i `status.lock`. Kad se fajl promeni
  (upis Agenta, `podesi-kiosk.sh`), kiosk izlazi sa 0, a servis ga (`Restart=always`) za 2 s pokreće sa novom
  konfiguracijom; Agentu je dovoljan upis. Restart petlje nema;
- maskira `sleep`, `suspend`, `hibernate` i `hybrid-sleep`. Na Debian VM-u je KDE uspavao gosta usred rada kioska;
- bez `--kiosk-boot` desktop ostaje, a servis se ručno pokreće sa `sudo systemctl start toppos-kiosk` (prelazi na
  tty1). Sa `--kiosk-boot` poziva `boot-mode.sh kiosk`.

**Proba pored desktopa** (desktop na tty1, `loginctl show-session <id> -p VTNr`): kiosk ide na tty2, a getty na tty2 se
maskira, da ga logind ne pokrene pri prelasku i tako ne ugasi kiosk (`Conflicts`). Maske i drop-in su u `/run`, pa
zajedno nestaju pri restartu:
```
sudo systemctl mask --runtime --now getty@tty2.service autovt@tty2.service
sudo mkdir -p /run/systemd/system/toppos-kiosk.service.d
printf '[Service]\nExecStartPre=\nExecStartPre=+/usr/bin/chvt 2\n' | sudo tee /run/systemd/system/toppos-kiosk.service.d/vt.conf
sudo systemctl daemon-reload
systemctl show toppos-kiosk -p ExecStartPre    # mora biti chvt 2
sudo systemctl start toppos-kiosk
```
Povratak: `sudo systemctl stop toppos-kiosk`, `sudo chvt 1`, `sudo rm -r /run/systemd/system/toppos-kiosk.service.d`,
`sudo systemctl daemon-reload`, `sudo systemctl unmask --runtime getty@tty2.service autovt@tty2.service`. Pošto cage ne
dozvoljava prelazak na drugi VT, skripta probe mora sama da vrati ekran (trap i vremenska granica).

Na Debian VM-u (VMware, `vmwgfx`) KDE posle povratka ostaje crn. KWin javlja „Page flip failed: No space left on device“:
cage je prikaz držao preko seatd-a, a KWin se vraća preko logind-a. Pomaže prelazak na drugi VT i nazad, odjava ili
restart. Na uređaju desktop ne radi pored kioska, pa ovo važi samo za probu pored desktopa.

Vraćanje na prethodno izdanje, pod bravom instalacije (da ga istovremeno čišćenje ne obriše) i atomski:
```
sudo flock -w 120 /opt/toppos-kiosk/.install.lock sh -c 'r=/opt/toppos-kiosk/releases/<staro> && test -x "$r/TopPos.Kiosk" &&
  ln -sfn "$r" /opt/toppos-kiosk/.current-new && mv -T /opt/toppos-kiosk/.current-new /opt/toppos-kiosk/current &&
  systemctl restart toppos-kiosk'
```
Restart je pod bravom i samo posle uspešne zamene linka.
Čuvanje stanja pri nadogradnji i potpis paketa dolaze u F5.

### Izdanja, brava i snimak Agenta

Dogovor sa Linux Agentom (29.11.2026; snimak u agentu 1.4.17/1.4.18):
- **Brava:** `/opt/toppos-kiosk/.install.lock` (folder je root 755, pa bravu ne može da drži `toppos`; ne `/run/lock`,
  koji je 1777, ni `/run/toppos-kiosk`, koji nestaje sa servisom), fajl root 0600 (ko može da ga otvori, može i da drži
  bravu), ekskluzivni `flock(2)`. `install.sh` je drži za ceo
  tok, uključujući čišćenje; čeka najviše 120 s, pa izlazi sa kodom **3** („zauzeto“). Agent drži istu bravu dok pravi
  ili vraća snimak (i dok instalira izdanje) i ne čeka u nedogled, nego odbija sa „instalacija u toku“.
- **Snimci Agenta** pokazuju na izdanje po imenu foldera u `releases/` (izdanje se ne kopira). Agent posle svake promene
  snimaka atomski upisuje `/var/lib/paketomat-agent/snapshots/releases-in-use`: jedno ime foldera po redu, LF, bez
  praznih redova.
- **Čišćenje** (`install.sh`, pod bravom, posle prebacivanja `current`) briše izdanja iz `releases/`, osim: novog,
  prethodnog aktivnog (ručno vraćanje promenom linka) i svakog imena iz `releases-in-use`. Nema ni spiska ni opisa
  snimaka (`snapshots.json`) = Agent nema snimaka. Opis postoji, a spisak ne (snimci agenta 1.4.17, pre prvog starta
  novijeg), fajl koji ne može da se pročita, ili red koji nije ime foldera (`[A-Za-z0-9._-]`, ne `.` ni `..`, ni prazan
  red): čišćenje se preskače — bolje višak izdanja na disku nego snimak bez programa. Čuva se i izdanje iz kog kiosk
  upravo radi (`/proc/<pid>/exe` procesa `TopPos.Kiosk`; instalacija ne restartuje servis); ako se ono ne može utvrditi,
  čišćenje se preskače. Linkovi i skriveni folderi (`.staging-*`) se ne diraju.
- **Oznaka izdanja** je jedno ime `[A-Za-z0-9._-]+` (proveravaju `publish.sh` i `install.sh`). Ponovljena instalacija
  istog paketa (isti sadržaj izdanja, npr. posle prekida) dovršava ostale korake; drugi sadržaj pod istom oznakom se
  odbija.
- **Prelaz sa starijeg Agenta:** Agent koji pravi ili vraća snimak bez ove brave (1.4.17) ne sme da radi tokom
  `install.sh`; redosled nadogradnje (prvo Agent sa bravom) je na strani Agenta.
- **Posle vraćanja snimka dpkg ne odgovara aktivnom izdanju** (proba na Kiosk4-Linux 29.11.2026): snimak vraća `current`
  i kopije konfiguracije, ali ne i dpkg, pa `dpkg-query -W toppos-kiosk` i dalje prijavljuje poslednji instaliran paket.
  Aktivno izdanje je ono iz `current/paketomat.ver`. Ponovna instalacija tog paketa (`apt-get install --reinstall`,
  `dpkg-reconfigure toppos-kiosk`) ponovo prebacuje `current` na njegovo izdanje: Agent tako može ponovo da ponudi isto
  izdanje (poredi `current`), a izdanje starije od onog koje vidi dpkg odbija — povratak na starije ide samo kroz
  snimak, ne kroz paket.

### Deinstalacija

Dogovor sa Agentom 29.11.2026; odluka korisnika: konfiguracija i stanje ostaju (kao `apt remove`), izdanja i snimci se
brišu. `install.sh` postavlja `/opt/toppos-kiosk/uninstall.sh` (root 755) iz izdanja koje instalira; izdanje bez nje
Agent odbija („nadogradi izdanje“).
- **Agent:** kapija (Force je probija), brava, `ShutdownApplication`, `systemctl stop`, pušta bravu, pa
  `systemd-run --wait --collect --unit=toppos-kiosk-install -- /opt/toppos-kiosk/uninstall.sh` (isto ime jedinice kao
  instalacija, pa je pokriva ista provera „instalacija u toku“). Posle izlaza 0 briše svoje snimke i javlja „odsutan“; ako
  skripta padne, a `current` i jedinica postoje, pokreće kiosk ako je radio.
- **Ručno:** `sudo /opt/toppos-kiosk/uninstall.sh` (sama zaustavlja servis ako radi).
- **Skripta, redom:** pozvana iz paketa (`/usr/lib/...`) prvo atomski postavi svoju kopiju u `/opt`; paket `toppos-kiosk`
  (ako je instaliran): zavisnosti iz `Depends` koje su na disku (i raspakovane) → `apt-mark manual`, pa `apt-get remove`
  (čeka dpkg bravu do 120 s, bez autoremove) — pre kiosk brave, kao `apt-get` u `install.sh` (postinst nepodešenog paketa
  drži dpkg bravu i čeka `.install.lock`), i pre jedinice, da neuspeh ostavi servis i `current`; brava `.install.lock`
  (zauzeta 120 s → 3, kiosk tada i dalje radi); pod bravom ponovo stanje paketa (u međuvremenu instaliran → 1) i
  `systemctl stop` (uvek, i dok servis čeka restart); ako je boot u kiosk bio uključen (link `multi-user.target.wants`, i
  kad je servis maskiran): oznaka `.desktop-ceka`, `disable` i link, pa `graphical.target` ako je podrazumevan
  `multi-user.target` a display manager postoji (oznaka čuva taj korak za ponovni prolaz); jedinica i drop-in folder,
  `daemon-reload`; sadržaj `/opt/toppos-kiosk` (izdanja, `current`, skripte), `uninstall.sh` poslednji. Svaka druga
  greška (apt-get 100, systemctl) izlazi sa 1, uz izvorni kod u poruci.
- **Ponovljiva:** prekinuta deinstalacija se dovršava ponovnim pokretanjem; dok `uninstall.sh` u `/opt` postoji, posao nije
  gotov. Prva instalacija iz `.deb`-a čiji je postinst pao pre `install.sh` nema skriptu u `/opt`: tada
  `/usr/lib/toppos-kiosk/paket/uninstall.sh` (ista skripta iz paketa).
- **Ostaje:** folder `/opt/toppos-kiosk` sa bravom `.install.lock` (novi fajl na istoj putanji bi bio druga brava za onoga ko
  čeka na obrisanom), `/etc/toppos-kiosk`, `/var/lib/toppos-kiosk`, `/var/log/toppos-kiosk`, korisnik `toppos`, seatd, maske
  spavanja i zavisnosti (ručno instalirane). Kiosk je odsutan kad nema `current` ni `uninstall.sh`.
- **Izlaz:** 0 = uklonjeno (i kad nema šta), 1 = greška, 2 = argumenti, 3 = brava.

## Instalacija sa ISO-a (bez pitanja)

Za nove paketomate: ISO od zvaničnog Debian 13 netinst-a sa odgovorima instalera (preseed), lokalnim repozitorijumom sa
svim paketima kioska i paketom kioska. Instalacija ne preuzima ništa sa mreže. Jedino pitanje je **izbor diska koji se
briše** (model, serijski broj, veličina; podrazumevano „Prekini“), pre bilo kakve izmene diska, da slučajan boot sa USB-a
ne obriše pogrešan računar. „Prekini“, greška pri izboru, izabran disk sa LVM-om, RAID-om ili btrfs-om (briše se samo
ručno), RAID na bilo kom disku računara (instaler bi ga pokrenuo), nečitljiv disk ili disk zamenjen dok je pitanje
otvoreno gase računar bez izmene diskova. Servisni korisnik ne sme biti rezervisano ni sistemsko ime (proverava
`napravi-iso.sh`). Na kraju se računar ugasi;
pre sledećeg uključivanja izvaditi USB, inače kreće nova instalacija.

Pravljenje (Linux ili WSL, običan korisnik; jednom `sudo apt-get install xorriso cpio dpkg-dev debian-archive-keyring`),
iz `.deb` paketa izdanja (`TopPos.Release`, `Installer/deb/`):
```
deploy/linux/iso/napravi-iso.sh --paket Installer/deb/toppos-kiosk_<verzija>_amd64.deb [--korisnik servis]
```
- kiosk se sa ISO-a instalira kao paket (`apt-get install` iz lokalnog repozitorijuma, `postinst` → `install.sh --deb`),
  isto kao nadogradnja kroz portal: dpkg od prve instalacije zna paket i verziju. Ishod se proverava (`current` mora biti
  izdanje iz paketa), inače instalacija staje sa greškom;
- netinst se preuzima sa cdimage.debian.org i proverava (SHA256SUMS sa potpisom Debian CD ključa, otisak u skripti); isto
  važi za ISO dat sa `--iso` (ranija tačkasta izdanja iz `cdimage/archive`);
- zavisnosti iz `Depends` paketa kioska (`paketi.txt` i ICU) i `iso/dodatni-paketi.txt` (`openssh-server`, `sudo`, `ifupdown`, `dhcpcd-base`,
  `python3`, `alsa-utils`, `curl` i `ca-certificates` za instalaciju agenta iz portala, `grim` za sliku ekrana iz agenta, `systemd-timesyncd` za tačan sat) se
  sa svim zavisnostima preuzimaju preko apt-a (potpis Debian arhive) u lokalni repozitorijum na ISO-u;
- lozinka servisnog korisnika se kuca pri pravljenju; u ISO ide samo heš. ISO zato nije za javno deljenje. Ishod je
  `Installer/iso/toppos-paketomat-debian13-<verzija>.iso` (van git-a) sa `.sha256`;
- servisni pristup za probu flote (dok daljinski pristup nije pouzdan; bez opcija ga nema): `--ssh-kljuc <fajl.pub>`
  upisuje javne ključeve u `~/.ssh/authorized_keys` servisnog korisnika, a `--servisna-prava` mu daje sudo bez lozinke
  (`/etc/sudoers.d/toppos-servis`) i čitanje dnevnika (grupe `adm`, `systemd-journal`). Uklanjanje sa mašine:
  `sudo rm /etc/sudoers.d/toppos-servis` i ključ iz `authorized_keys`. Ime ISO-a sa bilo kojom od ove dve opcije
  završava se sa `-servis`, da se ne zameni sa običnim;
- `--rustdesk <rustdesk-unattended-wayland-<verzija>-x86_64.deb>` (GitHub izdanje RustDesk-a; prima se samo fajl čiji je
  SHA256 u `iso/rustdesk.sha256`): paket sa zavisnostima ide u lokalni repozitorijum i instalira se; servis `rustdesk` je
  postavljen, ali nije uključen — podešavanje i sesiju korisnika `toppos` na seat0 radi Agent. Ime ISO-a dobija
  `-rustdesk<verzija>`;
- BIOS i UEFI: meni bez čekanja kreće instalaciju (tekstualni instaler).

Šta instalacija uradi (`iso/preseed.cfg`, `iso/toppos-early.sh`, `iso/toppos-late.sh`):

| Šta | Kako |
|---|---|
| Jezik, tastatura, vreme | `en_US.UTF-8` (+ `sr_RS.UTF-8`), `us`, Europe/Belgrade, NTP |
| Mreža | isključena tokom instalacije (ni tuđ preseed preko DHCP-a); na instaliranom sistemu žičani interfejsi dobijaju DHCP čim se kabl priključi |
| Disk | ceo izabrani disk, bez LVM-a (`atomic`), GRUB na isti; nude se samo unutrašnji diskovi (SATA, NVMe, eMMC; ne USB, prenosivi, instalacioni medij, eMMC boot oblasti, samo za čitanje) |
| Korisnici | root zaključan; servisni korisnik (podrazumevano `servis`) sa `sudo`; uz `--ssh-kljuc` / `--servisna-prava` i SSH ključ, sudo bez lozinke i grupe `adm`, `systemd-journal` |
| Paketi | osnovni sistem sa ISO-a, nadograđen iz lokalnog repozitorijuma (u njemu su i osnovni paketi u aktuelnim verzijama), bez desktopa; paketi kioska i SSH |
| Kiosk | paket `toppos-kiosk` (`postinst` → `install.sh --deb`) bez konfiguracije i bez boot-a u kiosk; ime računara `paketomat` |
| Izvori za ažuriranja | `deb.debian.org` i `security.debian.org`, uključuju se pri prvom boot-u (`toppos-apt-izvori.service`) |
| Log | `/var/log/toppos-instalacija.log` |

Posle prvog boot-a (lokalno ili preko SSH-a, `ssh servis@<adresa>`):
```
sudo /opt/toppos-kiosk/podesi-kiosk.sh --config /putanja/app-configuration.json [--ime <ime računara>]
sudo systemctl reboot
```
`podesi-kiosk.sh` upisuje konfiguraciju (provera JSON-a), nudi izbor serijskih portova (kao `hw-proba`), menja ime
računara i uključuje boot u kiosk. Privremeno je, dok ne stigne konačan način podešavanja mašine.

## Detekcija uređaja

Tehničar pronalazi POS terminal, barkod skener i kontroler brava (zahtev korisnika 1.12.2026), i po želji ih upisuje u
konfiguraciju. Ide uz program u svakom izdanju:
```
sudo systemctl stop toppos-kiosk
sudo /opt/toppos-kiosk/current/detect.sh            # samo izveštaj
sudo /opt/toppos-kiosk/current/detect.sh --write    # i upis u /etc/toppos-kiosk/app-configuration.json
sudo systemctl start toppos-kiosk
```
Opcije: `--json` (izveštaj kao JSON), `--serial <port>` (samo zadati portovi), `--range <opseg>` (mrežni kontroler i u
opsegu, npr. `192.168.1.0/24` ili `192.168.1.50`; najviše /22), `--tcp-port <n>` (radni port BU-a, podrazumevano 4001),
`--controller-type <Serial|SerialDailyExpress|NCU16L|NCU24L>` (model kontrolera koji je izabrao operater, odluka korisnika
3.12.2026: serijski modeli se probom ne razlikuju pouzdano). Uz izabran model proba se samo njegov protokol: serijski model
bez mreže, mrežni bez serijskih proba kontrolera. `--write` tada upisuje samo port ili adresu, a `Locker.ControllerType`
ne menja; izveštaj (i JSON, polje `ControllerType`) navodi izabran model, a drugi mrežni model na adresi BU-a je napomena.
Korak upisa (root) dobija izabran model i od `detect.sh`, ne samo iz izveštaja, i odbija izveštaj za drugi model.
Port serijskog kontrolera iz konfiguracije (tip ostaje) se ne daje drugom uređaju ni kad je nađen mrežni kontroler.
Izlaz: 0 svi uređaji nađeni, 1 neki nije nađen ili je nađen više puta, 2 detekcija ili upis nije izvršen (i kad je
prekinuta sa Ctrl+C). Log: `/var/log/toppos-kiosk/detekcija-*.log`.

Šta se proba, redom (port na kome je uređaj nađen se dalje ne proba):
1. **POS terminal** na svim serijskim portovima (9600, 115200): upit broja terminala (ReturnTID), nije plaćanje.
2. **Barkod skener** (9600, 115200): upit podešavanja.
3. **Serijski kontroler** (Serial i SerialDailyExpress, 115200, 9600): upit stanja vrata prvog modula (DD).
4. **Mrežni kontroler** (NCU16L, NCU24L iza BU modula), samo ako serijski nije nađen: ZNetCom UDP upit (port 8800, BU javlja
   IP i MAC i kad je van podmreže), web interfejs BU-a (port 80, `Zlgmcu`), a tek ako se BU ne javi ni jednim — provera
   radnog porta na svim adresama podmreže. Na nađenoj adresi jedna veza i upit stanja (NCU24L, pa NCU16L).

Probe samo čitaju; komande za otvaranje, restart i podešavanje se nikad ne šalju. Serijski portovi su oni koje uređaj
stvarno ima: `ttyS*` samo sa pravim UART-om, USB adapteri pod stabilnim imenom iz `/dev/serial/by-id`.

`--write` upisuje samo uređaj nađen tačno jednom: port i brzinu (POS, skener, serijski kontroler), tip kontrolera i
adresu BU-a. Ostatak konfiguracije ostaje; `PosTerminal.TerminalInstalled` se ne menja (samo napomena). Pre upisa nastaje
kopija `app-configuration.json.<vreme>.bak`; zamena je atomska, vlasnik i prava ostaju (`root:toppos 640`). Upis radi
root pod bravom instalacije (`/opt/toppos-kiosk/.install.lock`), a detekcija kao korisnik `toppos`; potrebna je postojeća
konfiguracija (šablon sa instalacije ili sa portala).

Na šta paziti:
- Kiosk mora biti zaustavljen: drži serijske portove i jedinu TCP vezu BU-a (skripta i program to proveravaju).
- Port na kome je drugi uređaj koji stalno šalje podatke zaustavlja probu POS-a tek posle roka (50 s po brzini).
- BU koji odbija vezu ili je van pretraženih adresa ostaje u napomenama izveštaja; adresu BU-a podesiti ZNetCom alatom
  ili ponoviti sa `--range`.
- Posle detekcije BU prima novu vezu tek posle ~1,5 s (kiosk se ionako pokreće kasnije).

## Čuvar ekrana

Pod cage-om sistemskog čuvara ekrana nema, pa ga crta kiosk: crna površina preko celog ekrana sa tekstom koji na
svakih nekoliko sekundi skoči na novo mesto. Podešava se u `app-configuration.json` (Agent ga šalje kao i ostatak
config-a; važi posle restarta kiosk-a). Sekcija nije obavezna; bez nje važe vrednosti iz primera:

```json
"ScreenSaver": {
  "Enabled": true,
  "IdleTimeInSeconds": 180,
  "Text": "Dodirni ekran",
  "TextColor": "White",
  "MoveIntervalInSeconds": 10
}
```

- `IdleTimeInSeconds` (30–3600): koliko dugo nema aktivnosti pre paljenja.
- `Text` (do 200 znakova): `\n` je novi red, npr. `"Dodirni ekran\nTouch the screen"`. U portalu (polje u jednom redu)
  se kucaju ista dva znaka `\` i `n`; kiosk ih prikazuje kao novi red.
- `TextColor`: ime boje (`White`, `Orange`, `Yellow`…) ili `#RRGGBB`; pozadina je uvek crna.
- `MoveIntervalInSeconds` (2–60): na koliko sekundi tekst menja mesto.
- Neispravna vrednost se zamenjuje podrazumevanom, uz upozorenje u logu; čuvar se zbog nje ne gasi. Pri startu log
  beleži podešavanja (`Čuvar ekrana: …`).

Pali se samo dok je kiosk slobodan: početni ekran, poruka „nije u funkciji“ i „čeka se konfiguracija“. Ne pali se u
toku korisnika (plaćanje, otvorena vrata), u servisnoj sesiji ni dok je otvoren status uređaja. Gase ga dodir, taster,
skeniran barkod i svaka promena stanja (i zahtev Agenta). Prvi dodir samo gasi čuvar i ne pritisne dugme ispod;
barkod se posle gašenja obrađuje kao i inače.

## Kursor miša

Kupac koristi dodir, pa je kursor skriven. Kad se miš pomeri (operater preko RustDesk-a ili USB miš), kiosk prikazuje
strelicu, da se vidi gde se klikće. Dodir je krije odmah, a bez pomeranja miša nestaje posle
`General.MouseCursorHideTimeInSeconds` sekundi (podrazumevano 10, opseg 0–3600; 0 = kursor se nikad ne prikazuje;
neispravna vrednost daje podrazumevanu, uz upozorenje u logu). Prikaz i skrivanje se beleže u logu (Debug,
`Kursor miša: …`); touchscreen koji se javlja kao miš tu se vidi kao „prikazan“ posle dodira.

`kiosk-session.sh` zato pokreće cage sa softverskim kursorom (`WLR_NO_HARDWARE_CURSORS=1`): kursor u posebnoj ravni ne
vidi RustDesk-ovo DRM hvatanje, a VMware konzola ga prikazuje i kad je providan. Do prvog ulaska pokazivača u prozor
kioska cage crta svoj kursor, pa dobija providnu temu iz paketa (`app/cursors`, `XCURSOR_PATH` samo za cage).

## Kiosk ili desktop pri boot-u

```
sudo /opt/toppos-kiosk/boot-mode.sh kiosk     # podrazumevani cilj multi-user.target + servis toppos-kiosk
sudo /opt/toppos-kiosk/boot-mode.sh desktop   # graphical.target (display manager), servis isključen
```

Promena važi od sledećeg boot-a; sa `--now` važi odmah (`systemctl isolate`). Menjaju se samo podrazumevani cilj i
uključenost servisa. Display manager (desktop) ostaje podešen kao pre, samo se u režimu kiosk ne diže, jer se
`graphical.target` ne dostiže.

Kad radi kiosk, do terminala se dolazi preko SSH-a ili ovako (cage ne dozvoljava prelazak na drugi VT):
1. Restart uređaja, pa u GRUB meniju taster `e`.
2. Na kraj reda koji počinje sa `linux` dodati `systemd.mask=toppos-kiosk.service systemd.unit=graphical.target`, pa
   `Ctrl+X`.
3. Sistem se diže u desktop bez kioska, samo za taj boot. Na uređaju bez desktopa se diže tekstualna prijava.
4. Posle prijave: `sudo /opt/toppos-kiosk/boot-mode.sh desktop`.

Ako GRUB meni ne stoji na ekranu, pri startu treba držati `Shift` (BIOS) ili pritiskati `Esc` (UEFI).

**Proba na VM-u:** pre `--kiosk-boot` napraviti snapshot (VMware: VM → Snapshot → Take Snapshot). Vraćanje snapshot-a
poništava sve.

## Kanal ka Agentu

Kiosk nudi Agentu isti protokol kao na Windows-u, preko Unix socket-a umesto named pipe-a. Dogovor je u ugovoru
„Transport na Linuxu“ (vault: `Biz/TopPos/Paketomat/Info/Ugovor pipe komandi/`). Na drugoj strani je Linux Agent (root
servis `paketomat-agent`). Kanal je na Linuxu **uvek uključen**, i kad u `/etc/toppos-kiosk/app-configuration.json` nema
sekcije `AgentCommunication` (od izdanja posle 4.0.14). Bez kanala Agent čita samo `status.lock`, pa ne dobija komande:
servisnu sesiju i otvaranje vrata, preuzimanje umesto primaoca, neevidentirane uplate i uredno gašenje. Na
RSBG-DE-99141 i RSBG-DE-Test111 je 19.12.2026 tako bilo, jer config sa portala sekciju nema, a kanal je do tada bio
podrazumevano isključen (kao u v2). Isključuje se samo radi dijagnostike:

```json
"AgentCommunication": { "Enabled": false }
```

| Šta | Gde |
|---|---|
| Socket | `/run/toppos-kiosk/agent.v1.sock` (`AgentCommunication.SocketPath`), prava `0600`, vlasnik `toppos` |
| Lock jedne instance kanala | `/run/toppos-kiosk/agent.v1.lock` (`flock`; drugi vlasnik → kanal se ne pokreće, Error u logu) |
| Folder | `RuntimeDirectory=toppos-kiosk`, `RuntimeDirectoryMode=0700` (isti folder je i `XDG_RUNTIME_DIR` za cage) |
| Dnevnik operacija Agenta | `/var/lib/toppos-kiosk/AgentOperations` (`OperationJournalFolder`, relativno prema folderu stanja) |
| Izjava za Agenta | `/var/lib/toppos-kiosk/status.lock` |

- systemd pravi folder pri startu servisa i briše ga pri zaustavljanju, pa posle `stop` socket ne postoji. Socket koji
  ostane posle pada kiosk pri sledećem startu zamenjuje; Agent do tada dobija `ECONNREFUSED`, tj. kanal nije dostupan.
- Kiosk prima samo root klijenta (`SO_PEERCRED`, uid 0). Vezu drugog klijenta zatvara bez odgovora i beleži uid i PID u
  logu. Folder `0700` ostale naloge ionako drži napolju.
- Druga putanja socket-a radi, ali kiosk upozorava u logu: Agent prihvata samo putanju ispod `/run/toppos-kiosk/`.
- Izjava u `status.lock` (tačka 5 ugovora) nosi `ProcessId`, `ProcessStartUtc`, `ProcessBootId` (`boot_id`),
  `ProcessStartTicks` (polje 22 iz `/proc/<pid>/stat`) i `AgentChannel.SocketPath`. Agent pre prve komande proverava da je
  proces na drugoj strani socket-a baš taj: uid `toppos`, PID, izvršni fajl `/opt/toppos-kiosk/current/TopPos.Kiosk`,
  `boot_id` i `starttime` (tačka 4). Kad je kanal isključen, `AgentChannel` izostaje, a Agent čita `Busy` iz fajla.
- Ručna provera na uređaju: test klijent `tools/TopPos.AgentPipe.TestClient` (ne ide u paket; samostalna kopija kao u
  `tools/install-e2e-agent-client.sh`). Pokreće se kao root sa proverom kao Agent:
  `sudo env -u SUDO_UID -u SUDO_GID ./TopPos.AgentPipe.TestClient --status-lock /var/lib/toppos-kiosk/status.lock`
  (podrazumevano nalog `toppos` i izvršni fajl izdanja). Bez `env -u` klijent pod sudo prima samo kiosk nalog pozivaoca
  (E2E). `--subscribe 30` prati status, a izlaz 7 znači da kiosk nije prošao proveru.

## Gašenje

Glavni proces servisa je `kiosk-session.sh`, koji pokreće cage sa kioskom. Servis ima `KillMode=mixed`, pa
`systemctl stop` i `restart` šalju SIGTERM samo toj skripti. Gašenje ide ovim redom:
1. Skripta prosleđuje SIGTERM kiosku i čeka ga.
2. Kiosk zatvara kontroler i upisuje završno stanje u `status.lock`.
3. Kad kiosk izađe, cage izlazi sam.

Granica je `TimeoutStopSec=30`; posle nje systemd šalje SIGKILL svima. Kad bi signal stigao svima odjednom, cage bi ugasio
prikaz dok kiosk još radi. Pri gašenju sistema servis staje pre seatd-a (`After=seatd.service`).

Kad kiosk padne, cage izlazi i servis se ponovo pokreće posle 2 s (`Restart=always`).

**Iscrtavanje (`WLR_RENDERER`).** `kiosk-session.sh` bira kako cage crta, osim kad je `WLR_RENDERER` zadat spolja
(drop-in servisa):
- VMware (drajver kartice `vmwgfx`): odmah softverski (`pixman`). Sa GPU iscrtavanjem RustDesk-ovo DRM hvatanje ne čita
  sliku (klijent stoji na „waiting for image“, proba na VM-u 2.12.2026), a pristup kartici `toppos` dobija kroz logind
  sesiju koju za RustDesk postavlja Agent.
- Ostalo: GPU; ako cage izađe sa greškom u prvih 5 s (npr. VMware bez 3D: „Unable to create the wlroots renderer“),
  pokreće se još jednom sa `pixman`.

**Gašenje na zahtev Agenta** (`ShutdownApplication`): kiosk proverava zauzetost i zabranjuje nove sesije u jednom koraku,
uredno se gasi i izlazi sa kodom **75**. Prihvata ga i pre prvog početnog ekrana (Idle), jer kiosk sa paketomatom koji
od pokretanja nije operativan (npr. kontroler vrata nedostupan) tu ostaje dok paketomat ne proradi; ugovor iz v2 tada
odgovara `NotReady`, pa bi Agent nadogradnju odlagao unedogled (E2E na Kiosk4 30.11.2026, odluka korisnika). Servis taj kod ne ponavlja i ne vodi kao pad (`RestartPreventExitStatus=75`,
`SuccessExitStatus=75`), pa kiosk ostaje ugašen dok ga Agent posle posla ne pokrene (`systemctl start`). Kod prolazi kroz
cage (od 0.2.0, Debian 13, cage vraća izlazni kod klijenta; 0.1.4 iz Debiana 12 uvek vraća 0, pa bi servis kiosk ponovo
pokrenuo) i kroz `kiosk-session.sh` (`exit` sa kodom cage-a; prekinut `wait` se ponavlja). SIGTERM (`systemctl stop`)
daje 0, osim posle prihvaćenog `ShutdownApplication` (tada 75). Agent posle izlaza procesa uvek radi sinhroni
`systemctl stop` (jedinica je još aktivna dok cage i skripta završavaju), pa posao, pa `systemctl start` i proverava novi
PID — ugovor `ShutdownApplication.md`, odeljak „Linux (kiosk v4)“.

**Zašto seatd, a ne logind sesija (`PAMName`).** Proba na Debian VM-u 10.11.2026 sa `PAMName`:
- logind premešta sve procese servisa u svoj `session-N.scope`;
- kad se taj scope gasi, kao pri gašenju sistema, paralelno sa servisom, svi procesi odmah dobijaju SIGTERM i SIGHUP;
- kiosk je od SIGHUP-a umro bez završnog upisa: `CleanShutdown=false` u 3 od 3 pokušaja;
- `KillMode` i SIGKILL posle `TimeoutStopSec` nisu pogađali procese u scope-u.

Sa seatd-om svi procesi ostaju u cgroup-u servisa. Kiosk od tada SIGHUP obrađuje kao zahtev za gašenje.

Proba sa seatd-om na istom VM-u, 10.11.2026 (`844c542`):

| Slučaj | Ishod |
|---|---|
| Start | Start stranica za ~7 s |
| `stop` | ~1 s, uredno (`CleanShutdown=true`) |
| `restart` | ~1 s, uredno |
| `stop` servisa i seatd-a jednom komandom, 3 puta | uredno svaki put; seatd staje tek posle kioska |
| Zamrznut kiosk | SIGKILL svim procesima posle 30 s, nijedan ne preživi |
| `kill -9` kioska | novi Start za ~10 s |

Bez korisničke sesije nema D-Bus-a, pa Avalonia beleži da AT-SPI i D-Bus nisu dostupni; kiosku to ne smeta. AT-SPI za
E2E radi u desktop sesiji (`doc/info/e2e.md`).

## Otvoreno (uređaj)

- Rotacija prikaza i touch-a: cage prati transformaciju izlaza; proveriti sa pravim touch-om kroz XWayland, kao i kratak i
  dug pritisak.
- Ako cage ili XWayland ne odgovaraju na uređaju, rezerva je X11 bez kompozitora: `xinit` + Xorg sa `-nocursor`, a
  rotacija preko `xrandr` i `xinput` matrice. Struktura servisa ostaje ista, menja se samo komanda u `kiosk-session.sh`.
- Serijski uređaji u `app-configuration.json` preko `/dev/serial/by-id/...`.
- ECR (Payten) čita `ecrcfg.xml`/`ecr.cfg` iz foldera programa (`/opt/.../current`, samo za čitanje) — odluka uz pravi
  POS.
- Daljinska podrška (zamena za RDP/AnyDesk).
- Zvuk: LibVLC preko ALSA (grupa `audio`, bez PipeWire-a i korisničke sesije) — proveriti izlaz na uređaju.