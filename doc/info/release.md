# Izdanje kiosk-a (Windows i Linux)

Izdanje se pravi na Windows-u (F5, odluke korisnika 29.11.2026). To je naslednik v2
`InnoSetup\increment-version-and-build.ps1`. Zvanično izdanje je samo Linux paket (v4 je samo za Linux od 1.12.2026):

```
deploy\build-release.cmd                    # patch: 4.0.3 → 4.0.4 (dvoklik radi isto)
deploy\build-release.cmd -Increment minor   # ili major; none = ista verzija, samo ako još nije izdata
```

`build-release.cmd` poziva `build-release.ps1` sa `-SkipWindows`; direktan poziv `.ps1` bez tog prekidača pravi i
Windows paket (traži Inno Setup).

Potrebno na mašini: .NET SDK, Git for Windows (Git Bash za `publish.sh`; njegov `xz.exe` pakuje sadržaj .deb-a — `data.tar.xz`,
oko 30 % manji paket od gzip-a, odluka 8.12.2026; druga putanja: `TOPPOS_XZ`), za Windows paket Inno Setup 6 (`ISCC.exe`) i privatni ključ
paketomata `r:\TopPos\paketomat\paketomat-signing.key` (isti kao za v2; bez ključa izdanja nema). `openssl` nije
potreban: potpisuje `tools/TopPos.Release` (.NET RSA, isti RSA-SHA256 PKCS#1 v1.5 kao `openssl dgst -sha256 -sign`).

## Šta nastaje (van git-a)

| Fajl | Za |
|---|---|
| `Installer\yyyyMMdd_Paketomat_Setup_<ver>_windows.zip` | portal: `Paketomat_Setup_<ver>.exe` (InnoSetup) + `release-info.json` + `release-info.sig` |
| `yyyyMMdd_Paketomat_Setup_<ver>_linux.zip` | portal: `toppos-kiosk_<ver>_amd64.deb` + `release-info.json` + `release-info.sig`; zvanično izdanje ide u `-LinuxReleaseDir` (podrazumevano `..\Paketomat.ServiceAgent\installer\output\linux`, uz pakete Agenta; folder mora postojati, inače izdanje ne počinje), proba u `Installer\proba\` |
| `Installer\deb\toppos-kiosk_<ver>_amd64.deb` | ručna instalacija: `sudo apt-get install ./toppos-kiosk_<ver>_amd64.deb` |

Posle uspešnog izdanja skripta upisuje novu verziju u `deploy/paketomat.ver`, dodaje red u `deploy/release-history.txt`
(datum, verzija, commit; prethodni red određuje spisak promena u manifestu) i pravi lokalni tag `v<ver>` (samo bez
neupisanih izmena); `git push --tags` radi korisnik. Oba fajla su **van git-a** (`.gitignore`, odluka korisnika
30.11.2026): stanje izdanja postoji samo na mašini za izdanja, pa ih treba čuvati u rezervnoj kopiji. Bez
`paketomat.ver` skripta odbija zvanično izdanje; poslednju izdatu verziju pokazuju i tagovi `v<ver>`. Zvanično izdanje uvek pravi Linux paket; Windows
paket samo bez `-SkipWindows` (v4 je samo za Linux od 1.12.2026, pa ga `build-release.cmd` uvek dodaje). Proba bez
menjanja verzije (izlaz u `Installer\proba\`, sme i jedna platforma):
`-Version 4.0.0-proba -KeyPath <test.key> -PublicKeyPath <test.pub> [-SkipWindows | -SkipLinux]`.

## Verzija

`deploy/paketomat.ver` (`X.Y.Z`, počinje sa 4.0.0). Oznaka izdanja je **tačno ta verzija**: na Linuxu ime foldera
`/opt/toppos-kiosk/releases/<ver>`, na obe platforme sadržaj `paketomat.ver` uz program, verzija u inventaru Agenta i
`version` u manifestu (server ih poredi kao tekst, najviše 32 znaka). Razvojni paket (`publish.sh` bez `--release`)
zadržava oznaku `dev-<vreme>-<commit>[-dirty]` i ne ide na portal.

## Paket za portal (potpisan manifest)

Oblik „potpisan manifest“ ServiceAgent-a (njegov doc „Verifikacija instalacionih paketa“, generator
`installer/generate-release-info.ps1`): ravan ZIP sa instalerom, `release-info.json` (UTF-8 bez BOM-a: `product`
`Paketomat`, `version`, `createdAt`, `gitCommit`, `gitBranch`, `changes`, `installer` sa SHA256 i starim potpisom
instalera, `platform` `windows`/`linux`, za Linux `arch` (`Architecture` iz samog `.deb`-a, `amd64`/`arm64`), `files`,
`install.type` `exe`/`deb`) i `release-info.sig` (binarni RSA-SHA256
nad `"Paketomat package manifest v1\n"` + tačni bajtovi manifesta). Svaki ZIP skripta na kraju proverava javnim
ključem `deploy/paketomat-signing.pub` po pravilima servera i agenta (`TopPos.Release verify`).

## Linux: `.deb` omotač

`toppos-kiosk_<ver>_amd64.deb` nosi izdanje iz `publish.sh --release` u `/usr/lib/toppos-kiosk/paket/`; `postinst`
ga instalira sa `install.sh --deb` (releases/current, brava, čišćenje — `doc/info/deploy-linux.md`). Zato dpkg ne briše
stara izdanja (vraćanje promenom linka, snimci Agenta), a zavisnosti (`paketi.txt` + `libicu76 | libicu74 | libicu72`)
rešava apt iz `Depends`. `install.sh --deb` ne zove apt-get i ne gasi ni ne pokreće servis. Uklanjanje paketa briše
samo `/usr/lib/toppos-kiosk/paket/`; izdanja, konfiguracija i jedinica ostaju (deinstalacija: `/opt/toppos-kiosk/uninstall.sh`).

**Neuspeh `install.sh` ne obara apt** (dogovor sa Agentom 30.11.2026): postinst javi grešku na stderr i izađe sa 0, pa
dpkg vodi paket kao instaliran (`ii`), a `current` ostaje na starom izdanju. Polupodešen paket bi svaki kasniji apt posao
(samonadogradnja Agenta, unattended-upgrades, ručni `apt install`) ponovo podešavao i tako prebacio `current` bez Agenta,
snimka i portala (nalaz E2E na Kiosk4 30.11.2026). Zato apt izlaz 0 nije dokaz instalacije: uspeh je
`current/paketomat.ver` = oznaka izdanja (Agent to proverava i ponavlja sa `--reinstall`); ručno — proveriti isto.

Agent (faza 4c, dogovor 29.11.2026): provera ZIP-a → snimak → ShutdownApplication + `systemctl stop` →
`apt-get install -y --reinstall ./toppos-kiosk_<ver>_amd64.deb` (bez Agentove brave: install.sh je uzima sam) →
`systemctl start` i potvrda novog PID-a; `current/paketomat.ver` = verzija iz manifesta.

## Windows: InnoSetup (osnovni)

`deploy/windows/Paketomat.iss`: self-contained win-x64, `C:\LockerStationV4`, nov AppId (ne dira v2 instalaciju),
`PrivilegesRequired=lowest`, tiha instalacija `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` kao v2. Kiosk koji radi se
zatvara (Restart Manager) i ne pokreće se ponovo. Konfiguracija mašine se ne isporučuje (bez nje kiosk čeka
podešavanje). Prelaz sa v2 (Migrator, `C:\LockerStation`, profil v4 u Windows Agentu, pokretanje) je F7.

Već izdata verzija (u `release-history.txt`) se ne gradi ponovo: isti commit kasnije daje drugačije binarne fajlove
(datum u `AssemblyVersion`), a uređaj sa tom verzijom bi drugi sadržaj odbio ili pogrešno prijavio. Paketi nastaju u
privremenom folderu i objavljuju se tek kad su svi provereni; neuspeh ne dira raniji komplet.

## Otvoreno

- Server danas prima samo Windows paketomat, a Linux agent nema `install-paketomat` (ServiceAgent, faza 4c).
- ISO i dalje instalira `tar.gz` kroz `install.sh`; prelaz na `.deb` iz lokalnog repozitorijuma ISO-a kasnije.
- Windows instaler nije probao na VM-u (instalacija, nadogradnja, zatvaranje kiosk-a); prelaz sa v2 — F7.
- `install.sh` nije transakcioni: jedinica i konfiguracija (`--config`) se zamenjuju pre `current`; ako aktivacija
  padne, staro izdanje radi sa novom jedinicom. Agentov snimak pre nadogradnje to vraća (4c); ručno: ponoviti instalaciju.
- Samo `apt-get remove toppos-kiosk` ostavlja kiosk uključen (izdanja i jedinica su van paketa), a `apt autoremove` posle
  toga može da ukloni zavisnosti. Deinstalacija je `/opt/toppos-kiosk/uninstall.sh` (`doc/info/deploy-linux.md`), koja pre
  uklanjanja paketa označi njegove zavisnosti kao ručno instalirane (`apt-mark manual`).
- `linux-arm64` (`--arch arm64`): alat ga podržava, skripta pravi samo `amd64`.