# Plan: Paketomat v4 — Avalonia za Linux i Windows

> Putanje i reference `fajl:linija` u ovom planu odnose se na **`Paketomat.v2`** na commit-u `0029647`, osim gde
> piše drugačije. Plan je prenet iz v2 (`doc/plan-linux.md`) 9.11.2026.

Status: **F0a završen 9.11.2026** (sekcija 10); F0b završen 23.12.2026 (korisnik 23.12.2026: ISO, dodir, kontroleri, skener, POS, zvuk, gašenje i nestanak struje provereni na pravom uređaju; PenPOS/ESIR se ne koristi ni na jednom paketomatu). Nastalo 9.11.2026 iz pregleda koda v2 na grani `dev` (`0029647`), dopunjeno
Codex review-om (sekcija 9). Prvi korak je proba na Linuxu (F0); nastavak zavisi od odluke klijenta. Cilj je da v4
bude naslednik v2 na **obe** platforme.

---

## 1. Odluke

| Odluka | Izbor |
|---|---|
| UI | **Avalonia UI, besplatni (MIT) paket.** Plaćeni paketi ili XPF samo ako proba pokaže konkretnu potrebu |
| .NET | **.NET 10 LTS** (.NET 9 izlazi iz podrške 10.11.2026) |
| Projekat | **Zaseban**: `E:\VS\TopPos\Paketomat.v4.Avalonia`, sopstveni GitHub repo i solution. `Paketomat.v2` (WPF, Windows) ostaje netaknut |
| Platforme | **Samo Linux** (odluka korisnika 1.12.2026; ranije Linux i Windows iz istog koda). Windows paketomati ostaju na v2 dok ih ne zamene Linux mašine; platformski sloj (sekcija 1a) ostaje, uklanjanje Windows dela — backlog „v4 samo za Linux“ |
| Proba | F0 je **početak pravog projekta**, ne prototip za bacanje; radi se na Linuxu jer je tamo rizik |

### Posledica zasebnog projekta

Jezgro (workflow, activator-i, servisi, kontroleri, ECR, PenPOS, ugovor sa Agentom) se **kopira** iz v2 i tamo menja.
Isti model kao `Tools/TopPos.Technician` — duplikacija je namerna, ali **vremenski ograničena**.

- Prednost: v2 i produkcija na Windows-u ne trpe nikakav rizik; nema prerade v2 radi apstrakcija.
- Cena: dok poslednji Windows paketomat ne bude zamenjen Linux mašinom, ispravke se prenose ručno između dva koda (F7 je
  otkazana 1.12.2026).
- Pravilo: v4 vodi `PORTED_FROM.md` — iz kog v2 commit-a je koji deo kopiran; pri svakom v2 izdanju proveriti šta
  od izmena treba preneti.
- Od 1.12.2026: v2 dobija samo ispravke i usklađivanje ponašanja sa Agentom; nove funkcije (čuvar ekrana, prepoznavanje
  uređaja, čarobnjak) samo u v4. v2 se gasi kad poslednji Windows paketomat bude zamenjen.

## 1a. Platformski sloj

Sve razlike između Windows-a i Linuxa idu iza interfejsa sa dve implementacije; ostatak koda ne sme da proverava
platformu. Windows implementacije se uglavnom prenose iz v2.

| Interfejs (radni naziv) | Windows | Linux |
|---|---|---|
| `IAgentChannelTransport` | named pipe + SID, `FirstPipeInstance` (iz v2 `AgentCommunication/`) | Unix socket + `SO_PEERCRED` |
| `IShutdownSignal` | kraj Windows sesije — **isti redosled kao v2** (završni upis pre odgovora Windows-u, 51f479b) | SIGTERM (`PosixSignalRegistration`) |
| `ISingleInstanceGuard` | named mutex (`Global\` ako ceo uređaj) | `flock` u `/run` |
| `IProcessInfo` | `kernel32` (iz v2 `StatusDeclaration`) | `/proc/self/stat` |
| `IAppPaths` | `C:\LockerStation\...` | `/opt`, `/etc`, `/var/lib`, `/var/log` |
| `ISerialPortCatalog` | `COMn` | `/dev/serial/by-id`, `/dev/ttyUSB*`/`ttyACM*` |
| `IAudioPlayer` | izabrana besplatna biblioteka, ista na obe ako može | GStreamer / LibVLCSharp / `paplay` |
| Isporuka | InnoSetup (iz v2) | `.deb` + systemd |

- CI gradi i pokreće testove na **obe** platforme od F0.
- Razvoj teče na Windows-u sa simulatorima — v4 mora stalno da radi i tamo.
- Proveriti: da li Avalonia na Windows-u daje istu garanciju kod kraja sesije kao WPF `OnSessionEnding`; ako ne,
  Windows implementacija `IShutdownSignal` hvata `WM_QUERYENDSESSION` direktno.

## 2. Polazno stanje (v2)

| Deo | Stanje | Posledica |
|---|---|---|
| `TopPos.Service`, `TopPos.LockController*`, `TopPos.ECR`, `TopPos.PenPosService`, `Flatsoft.Common`, `TopPos.Agent.Contracts` | `net9.0` | Kopira se; proveriti ponašanje na Linuxu |
| `TopPos.Client.WPF/Workflow/` | bez `System.Windows`, ali `StatusDeclaration.cs` ima kernel32 P/Invoke | Kopira se uz zamenu P/Invoke-a |
| `MainWindow/` (activator-i, `IWorkflowHost`) | vezano za WPF: `IWorkflowHost.cs:56` izlaže `UserControl`, `RecipientFlowActivator.cs:40` pravi WPF stranice | Navigacija i fabrika prikaza se prave iznova |
| ViewModel-i | delom WPF tipovi: `RecipientFiscalReceiptViewModel.cs:64` (`BitmapImage`), `RemoteServiceViewModel.cs:445` (`SolidColorBrush`), `Flatsoft.Common.UI/RelayCommand.cs` (`CommandManager`) | Neutralni tipovi ili Avalonia ekvivalenti |
| XAML klijenta | 160 fajlova (~13k linija), 20 stranica, 6 layouta (`ResourceDictionary` + `TemplateSelector`), brendovi preko `Brands/<Brand>/theme.xaml` | Prepis. ~8 `Storyboard` deklaracija (`Resources/Common.xaml`, `Styles.xaml`, Barcode, QRCode), `EventTrigger`/`BeginStoryboard` (`Common.xaml:45`), template triggeri (`NumericKeypad.xaml:29`) |
| `LanguageManager` | `Flatsoft.Common/LanguageManager.cs:14`, već neutralan | Kopira se |
| `Flatsoft.Common.UI/ButtonPressBehavior.cs` | mouse događaji (`:38`), `Mouse.LeftButton` (`:62`) | Prepis na pointer/touch, sa zabranom tokom plaćanja |
| LockerSimulator, ServerSimulator, Configurator, Technician | WPF | Simulatori potrebni za razvoj; ostali kasnije |
| `Tests/TopPos.Workflow.Tests` | WPF tip projekta, `AgentPipeServerTests.cs:22` statički `WindowsIdentity` | Kopirati čiste testove |
| `Tests/TopPos.E2E.Tests` | FlaUI, zasebni procesi (`KioskSession.cs:419`), psexec (`LocalSystemAgentClient.cs:60`) | Nov harness |
| Build | `TopPos.Client.WPF.csproj:95` zove `git.exe`; `global.json` SDK 9.0.306 | `git` bez `.exe`, .NET 10 |

## 3. Windows-specifična mesta i zamene

1. **Kanal ka Agentu** — `AgentPipeSecurity.cs`, `AgentPipeServer.cs` (`FirstPipeInstance`, `:114`),
   `AgentPipeConnection.cs` (provera identiteta klijenta, `:153`). Named pipe na Linuxu = Unix domain socket; nema
   `PipeSecurity`, SID-ova, `WindowsIdentity`, `advapi32`. Zamena: prava na socket fajlu + `SO_PEERCRED` (uid/pid).
   Agent proverava PID servera (`Tools/TopPos.AgentPipe.TestClient/Program.cs:458`). Dogovoriti: obostrani identitet,
   vlasnik i lokacija socket-a, zauzeto/zastarelo ime, redosled starta i gašenja. Identitet procesa u `status.lock`
   (`ProcessStartUtc`): v4 ga na Linuxu računa iz `/proc` (`btime` + `starttime` / `CLK_TCK`, `LinuxProcessInfo`), ali
   `btime` se menja posle skokovite korekcije sata — za stabilno povezivanje predložiti `boot_id` + sirovi `starttime`
   (Codex review 9.11.2026). Zahtev ide u
   `doc/notes/Info/Ugovor pipe komandi/`. `AgentProtocol.Version` se ne menja.
2. **Gašenje** — `App.xaml.cs` (`OnSessionEnding`), `LockControllerShutdown.cs` → SIGTERM od systemd-a
   (`PosixSignalRegistration`) + `TimeoutStopSec`. Logika „završni upis pa izlaz" se prenosi.
3. **`StatusDeclaration`** — `kernel32` (`:53`) → `Process.StartTime` ili `/proc/self/stat`. Značenje `status.lock`
   izjave ostaje isto.
4. **Jedna instanca** — `App.xaml.cs:113` named mutex; na Unix-u je od .NET 9.0.21 podrazumevani opseg korisnički.
   Odlučiti: ceo uređaj ili sesija; verovatno `flock` na fajlu u `/run`.
5. **Putanje i stanje** — jezici preko Windows literala (`App.xaml.cs:250`), `status.lock` uz binarije
   (`App.xaml.cs:162`), redovi potvrda relativni (`AppConfiguration.cs:166`), ECR piše `Log\...` u `BaseDirectory`
   (`TopPos.ECR/ECR/EcrLog.cs:78`). Razdvojiti: program `/opt/...`, konfiguracija `/etc/...`, stanje i redovi
   `/var/lib/...`, logovi `/var/log/...`. Linux razlikuje velika i mala slova u imenima fajlova.
6. **Zvuk** — `Flatsoft.Common.UI/AudioPlayer.cs` (WPF `MediaPlayer`) → besplatno: GStreamer, LibVLCSharp ili `paplay`.
7. **QR** — `QRCodeService.cs` (`System.Drawing.Common`, `BitmapImage`) → `QRCoder` PNG → Avalonia `Bitmap`.
8. **Serijski portovi** — `Flatsoft.Common/SerialClient.cs:278` već čita preko `BaseStream.ReadAtLeastAsync`; POS V3
   koristi `ReadByte` (`CommunicationPortV3.cs:278`). Nova petlja nije potrebna unapred. Proveriti: timeout,
   cancellation, isključivanje/uključivanje USB-a, drajvere adaptera. Portovi `/dev/ttyUSB*`/`/dev/ttyACM*`, stalna
   imena kroz udev (`/dev/serial/by-id`), korisnik u grupi `dialout`.
9. **ECR** — klijent nameće Ingenico (`PosClient.cs:159`) i V3 (`PosClient.cs:380`). Registry pretraga po VID/PID
   (`CommunicationPortV3.cs:60`) radi samo za Castles; `hwid.cs` (WMI) se poziva samo iz `calculateProdKey`
   (`EcrPortV1.cs:669`) za koji nema poziva. **Nije bloker**; uslovni rizik ako se uvede drugi POS.
10. **Configurator** — `ToLower()` nad imenom porta (`ControllerViewModel.cs:81`, `PosViewModel.cs:60`,
    `ScannerViewModel.cs:36`) i lista COM1–COM25 (`Shared/CfgParameters.cs:31`) → enumeracija Linux portova, bez
    menjanja velikih/malih slova.
11. **Fiskalizacija** — `RecipientFlowActivator.cs:542` traži račun, `PenPosServiceClient.cs:230` HTTP `/invoice`.
    **Nije potvrđeno da PenPOS/ESIR postoji ili radi uz Linux kiosk** — proveriti u F0.

## 4. Izbor GUI-ja

| Opcija | Napor (Avalonia = 1×) | Licenca | Ocena |
|---|---|---|---|
| **A. Avalonia UI** | 1× | MIT, besplatno | **Izabrano.** Najbliže WPF-u, zrelo, X11/Wayland, kiosk |
| B. Avalonia XPF | najmanji UI posao | Business 29.500 € po aplikaciji (+21.250 € ako je „embedded Linux") | Rezerva ako proba A pokaže preveliki trošak; probna licenca preko njihovog tima. `MediaPlayer` po Codex-u nije podržan (nije provereno) |
| D. Uno Platform | ~1–1,3× | Apache-2.0 | Jedina dodatna ozbiljna opcija; WinUI XAML, na Linuxu potvrđen X11, Wayland ne; nema gotovog Linux UI testiranja. Prednost samo uz budući web/mobilni UI |
| C. Blazor + Chromium kiosk | ~1,2–1,6× | MIT/BSD | Ceo UI u HTML/CSS; Photino i Electron.NET slično |
| Qt Quick (QML) | ~1,4–2× | LGPLv3/GPL ili komercijalna | Samo uz embedded strategiju; C# most je pre-release |
| Flutter + .NET preko IPC-a | ~1,5–2× | BSD-3 | Dva jezika; UI mora da obnovi stanje usred plaćanja bez ponovne naplate |
| Slint + .NET preko IPC-a | ~1,5–2,2× | GPLv3 ili komercijalna (verovatno embedded) | Nema C# integracije |
| OpenMaui (nezvanični MAUI za Linux) | ≥1× | MIT | Odbačeno: MAUI XAML dalje od WPF-a (nema `Storyboard`/`EventTrigger`), jedna firma, mali projekat, kiosk i `AutomationId` nedokumentovani |

Zvanični Microsoft MAUI nema Linux.

### Avalonia paketi

| Paket | Cena (bez PDV-a) | Potrebno? |
|---|---|---|
| Free | 0 € | **Da** — ceo framework |
| Plus | 299 €/god. po programeru | Ne (DevTools, Hot Reload — udobnost) |
| Pro | 899 €/god. po programeru | Možda — samo Media Player; On Screen Keyboard nije potreban (imamo `NumericKeypad`) |
| Enterprise | od 21.000 €/god. (3 programera) | Ne, osim ako klijent traži ugovorenu podršku |

## 5. F0 — Proba (4–5 nedelja)

Cilj: na ciljnom Linux uređaju dokazati najrizičnije delove jednim kompletnim tokom i dobiti pouzdanu procenu ostatka.

**Obim**
- Tok **preuzimanja paketa od primaoca** od početka do kraja: šifra → plaćanje (POS) → fiskalni QR → otvaranje vrata →
  povratak na početni ekran
- 1 layout, 1 brend
- Jezgro za taj tok kopirano iz v2 (`0029647` ili novije) u v4, sa navigacijom, fabrikom prikaza, tajmerima i
  neutralnim tipovima slika i boja — struktura koja ostaje i posle probe

**Mora da se dokaže**
- [~] Kratki i dugi pritisak (touch), Home zaključan tokom plaćanja — Home zaključan uživo (UIA/AT-SPI); kratak/dug
      pritisak samo Headless testovima; stvaran touch — F0b
- [x] Animacije (`EventTrigger`/`Storyboard` ekvivalenti), zvuk, QR
- [x] Gašenje preko SIGTERM sa završnim upisom (systemd na uređaju — F0b)
- [ ] Kiosk sesija: distribucija (Ubuntu 24.04 LTS ili Debian 12), `cage` (Wayland) ili X11, autologin, rotacija za
      portrait (prikaz **i** touch koordinate), bez screensaver-a, zaključano bez izlaza na desktop
- [ ] Daljinska podrška na Linux uređaju (šta menja RDP/AnyDesk), bez desktopa: RustDesk pod `cage`-om, ako ne prođe
      `wayvnc` kroz SSH tunel ili VPN (plan Linux agenta, odluke 24.11.2026); proba sa instalacijom sa ISO-a
      (`deploy/linux/iso`) kod operatera, uz prijavu na portal
- [x] Jedan serijski kontroler i jedan TCP kontroler (NCU16L/24L) na Linuxu — TCP (NCU24L sim) da; serijski na pravom uređaju (F0b, 23.12.2026)
- [x] Pravi POS i PenPOS/ESIR ako su dostupni, inače simulatori — simulatori da (svi POS scenariji); pravi POS na uređaju (F0b, 23.12.2026); PenPOS/ESIR se ne koristi
- [x] Build i testovi u CI na Linuxu i Windows-u od prvog dana; verzija Avalonia i backend-a fiksirana
- [x] Platformski sloj (sekcija 1a) postoji kao struktura; za probu potpuno implementirane samo Linux strane koje
      tok koristi, Windows strane koliko treba za razvoj sa simulatorima

**Van probe**
- Agent kanal (samo pisani dogovor transporta sa Agent stranom), nadogradnja, potpisivanje, E2E, ostali tokovi,
  ostali layouti i brendovi

**Ishod**
- Spisak: šta je radilo direktno, šta zaobilazno, šta nije rešeno besplatnim paketom
- Procena ostatka na osnovu stvarnog tempa
- Odluka: nastavak (A), dokupljivanje paketa, ili XPF probna licenca — sa konkretnim razlogom

## 6. Nastavak posle odluke klijenta

### F1 — Ostatak jezgra (2–3 nedelje) — urađeno 25–26.11.2026, pun E2E prošao na Debianu i Windows-u (sekcija 11)
- [x] Svi tokovi: kurirsko preuzimanje i ostavljanje, ostavljanje pošiljaoca, servisni režim (servis i preuzimanje na
      zahtev Agenta bez transporta — transport je F2)
- [x] Čisti workflow testovi kopirani i zeleni na Linuxu

### F2 — Platformski servisi i Agent (2–3 nedelje) — urađeno 26–27.11.2026
- [x] Stavka 1 iz sekcije 3 (kanal ka Agentu): transport iza `IAgentChannelTransport` — named pipe kao v2 (Windows) i
      Unix socket po ugovoru „Transport na Linuxu“ (`/run/toppos-kiosk/agent.v1.sock`, folder `0700`, `agent.v1.lock`,
      klijent samo root preko `SO_PEERCRED`); izjava u `status.lock` sa `ProcessBootId`, `ProcessStartTicks`,
      `AgentChannel.SocketPath`; kanal povezan u `KioskHost` kao v2. Stavke 2–5 urađene u F0; stavka 8 radi na pty parovima
      simulatora, pravi USB adapteri ostaju za uređaj (F0b).
- [x] Agent kanal po dogovoru: odluke D1–D5 (`tasks/todo.md`) prihvaćene; test klijent `tools/TopPos.AgentPipe.TestClient`
      za oba transporta, sa proverom kioska kao Agent (tačka 4); E2E scenariji Agenta iz v2 na oba transporta (Windows
      `psexec -s`, Linux `sudo -k -n` uz `tools/install-e2e-agent-client.sh`). Linux ServiceAgent (drugi repo) još ne
      postoji; povezivanje sa portalom čeka njegovu fazu 4.
- [x] Servisna sesija dok je paketomat van funkcije (odluka 27.11.2026): sesija ima prednost — poruka o kvaru je sklonjena
      i kiosk prima unos dok traje, posle nje se poruka vraća. Isto treba u v2 (paket za v2).
- Rezultati: Agent E2E Windows 26/26 (`2bf907b`), Debian 23 prošlo, 3 preskočena (pravi miš), posle ispravke čitanja
  praznog teksta preko AT-SPI (`4d2322b`). Jezgro Windows 955, Linux 963 (10 preskočeno) + 43 UI.
- Pun E2E na kraju F2 (`5ac9e52`, 27.11.2026): Windows 177/177 (2 preskočena, F7; 2 h 9 min), Debian 163 prošlo,
  0 palo, 14 preskočeno (12 pravi miš, 2 F7; 1 h 17 min).

### F3 — UI (5–7 nedelja kiosk + 2–3 nedelje alati) — urađeno 27–28.11.2026, pun E2E na ekranima flote (sekcija 12)
- [x] Sve stranice × 6 layouta, svi brendovi (`cd1f219`, `1051e47`, `6b9f644`, `19fdb4a`); pun E2E na `6b9f644`
      (28.11.2026, 1024×768): Windows 177/177 (2 preskočena, F7), Debian 163 prošlo, 0 palo, 14 preskočeno
- [x] Pun E2E na ekranima flote (`9d0f539`, 28.11.2026, `TOPPOS_E2E_SCREEN`): 1280×800 i 600×1024 — Windows 187/187
      (2 preskočena, F7), Debian 173 prošlo, 0 palo, 14 preskočeno, na obe rezolucije
- [-] LockerSimulator, ServerSimulator sa GUI-jem — ne prenose se (odluka 28.11.2026): razvoj je na Windows-u, kiosk u
      Linux VM-u se povezuje na v2 GUI simulatore (server, NCU24L preko mreže); serijski uređaji na Linuxu preko v4
      simulatora bez GUI-ja (pty)
- [-] Configurator (stavka 10) — ne prenosi se (odluka 28.11.2026): na Linux paketomatu kiosk je jedina GUI aplikacija,
      konfiguraciju menja portal. Alati za Linux posle kioska. Technician na kraju (seli se u Locker Station Services)

### F4 — Testovi (3–4 nedelje) — urađeno 28.11.2026, pun E2E prošao na Windows-u i Debianu (sekcija 13)
- [x] Odvojeno: čisti testovi, platformski IPC, stvarna kiosk sesija
- [x] E2E: Avalonia Headless za UI logiku + AT-SPI ili sopstveni hook za pravu sesiju; `AutomationId` se prenosi;
      pravi pritisak na Linuxu kao dodir virtuelnog touchscreen-a (uinput)
- [x] Testovi gašenja preko SIGTERM, i tokom pokretanja dok kiosk čeka uređaje
- [x] POS simulator: com0com → pty par simulatora (`PtySerialPair`), umesto `socat`

### F5 — Isporuka i operativa (3–4 nedelje)
- [x] Samostalan `linux-x64` build, `.deb` (omotač izdanja, `postinst` → `install.sh --deb`) i tarball, systemd servis,
      korisnik programa; izdanje za Windows i Linux jednom skriptom na Windows-u (`deploy/build-release.ps1`, `doc/info/release.md`)
- [x] Potpis i manifest izdanja sa oznakom OS-a (`platform`, `install.type`; potpisan manifest kao ServiceAgent) —
      dogovor sa Agentom 29.11.2026 (4c: server prima linux paketomat, `apt-get install --reinstall ./…deb`); `arch` za Linux
      (`Architecture` iz `.deb`-a) od 2.12.2026
- [x] Prva nadogradnja kroz portal i Agenta (4c, agent 1.4.20) na Kiosk4-Linux 29.11.2026: paket `4.0.0-proba` (pravi
      ključ), snimak, `ShutdownApplication` (izlaz 0,4 s), `apt-get install --reinstall`, novi PID potvrđen kanalom, kiosk
      do Ready; čišćenje je sačuvalo izdanje iz snimka Agenta
- [x] Vraćanje snimka Agenta na Kiosk4-Linux 29.11.2026: snimak sa starijim izdanjem, `ShutdownApplication` (0,2 s),
      `current` i konfiguracija iz snimka, novi PID potvrđen, kiosk do Ready; dpkg posle toga i dalje prijavljuje
      poslednji paket (`doc/info/deploy-linux.md`)
- [x] Nadogradnja i vraćanje čuvaju redove potvrda i stanje (2.12.2026, analiza koda): redovi su u folderu stanja
      (`/var/lib/toppos-kiosk`), van izdanja; `install.sh` ga ne menja, snimak Agenta ga ne snima ni ne vraća
      (`LinuxKioskSnapshots.DefaultFiles`), pa je nadogradnja za red isto što i restart — pokriva E2E
      (`PaymentConfirmationQueueTests`, `ServerConfirmationRetryTests`, `DoorStatusPersistenceTests`). Format reda od 4.0.1
      nije menjan; pri promeni formata razmotriti čitanje između starijeg i novijeg izdanja
- [x] Logovanje: putanje iz `IAppPaths` (`/var/log/toppos-kiosk`, `LogsDirectory`), Seq samo u DEBUG kao v2; logovi
      stariji od 90 dana (i prethodnih izdanja, ECR) se brišu pri pokretanju — odluka korisnika 29.11.2026
- [x] Zahtevi Linux agenta posle E2E na Kiosk4-Linux (28.11.2026): `curl` u ISO; šablon konfiguracije bez LockerId-a
      iz flote i stanje „konfiguracija nije spremna“ bez restart petlje; oznaka izdanja najviše 32 znaka; čišćenje
      starih izdanja ne briše izdanje iz snimka agenta (zajednička brava sa `install.sh`); provera zauzetosti i zabrana
      novih sesija u jednom koraku pre `systemctl stop` (`ShutdownApplication`, izlaz 75); posle E2E 4c i deinstalacije
      (agent 1.4.21, 30.11.2026) `ShutdownApplication` se prihvata i u Idle (kiosk bez operativnog paketomata od pokretanja);
      E2E `4.0.0-proba6-idle` na Kiosk4 30.11.2026: u Idle bez kontrolera restart, stop i deinstalacija prošli bez Force
- [x] Detekcija uređaja za tehničara (zahtev korisnika 1.12.2026): `TopPos.Kiosk --detect` / `detect.sh [--write]` — POS,
      skener, serijski (Serial, SerialDailyExpress) i mrežni kontroleri (NCU16L/NCU24L iza BU: UDP, web interfejs, radni
      port), samo upiti za čitanje; upis u konfiguraciju atomski, pod bravom instalacije (`doc/info/deploy-linux.md`). E2E na
      Kiosk3 sa simulatorima 1.12.2026; na pravom hardveru (POS, skener, BU) još nije probano. `--controller-type` (zahtev
      Agenta, odluka korisnika 3.12.2026: model bira operater u portalu): proba samo izabranog modela, upis bez
      `Locker.ControllerType`; Agent poziva `detect.sh --write --json` (komanda `detect-devices`)
- [x] Čuvar ekrana (odluka korisnika 7.12.2026, umesto ODL-066 — zasebnog programa sa `swayidle` i servisom
      `toppos-screensaver`): sloj u glavnom prozoru kiosk-a, sekcija `ScreenSaver` u `app-configuration.json`
      (`doc/info/deploy-linux.md`). Pali se samo dok je kiosk slobodan (Idle, Start; i kad paketomat nije u funkciji i dok
      čeka konfiguraciju); gase ga dodir, taster, barkod i promena stanja; prvi dodir ne stiže do kiosk-a. Gašenje ekrana
      nije planirano. E2E `ScreenSaverTests` na Kiosk3-Linux (.63, cage, uinput dodir) 7.12.2026: prvi dodir ne
      pokreće tok; CPU kiosk-a ~9,5 % jezgra i sa čuvarom i bez njega. Izgled (VMware konzola) korisnik potvrdio 7.12.2026
- [x] Kursor sakriven nad celim kiosk-om (`Cursor="None"` na glavnom prozoru, odluka korisnika 8.12.2026): na pravom
      računaru pod cage-om bio je vidljiv (verovatno touchscreen koji se prijavi i kao miš); servisni meni, ako bude, s tastature
- [x] Kursor cage-a u centru ekrana do prvog ulaska pokazivača u prozor (9.12.2026, ServiceAgent; pokazivač je i virtuelni
      miš RustDesk-a): paket nosi providnu temu `app/cursors/default` (Xcursor 1×1, pravi je `publish.sh`), a
      `kiosk-session.sh` postavlja `XCURSOR_PATH` (cage ne čita `XCURSOR_THEME`, wlroots učitava temu „default“). Proba na
      .82 (VMware konzola, korisnik 9.12.2026): bez teme kursor u centru, sa temom ga nema (hardverski i softverski kursor,
      ponovljeni restart). Posle izdanja 4.0.11 kursor se u VMware konzoli ipak video (posle boot-a, na čuvaru ekrana), a slika
      u ravni kursora je bila potpuno providna (pročitana iz DRM bafera): VMware prikazuje kursor čim ravan ima bilo kakvu
      sliku. Zato na vmwgfx `kiosk-session.sh` uključuje i `WLR_NO_HARDWARE_CURSORS=1` (softverski kursor); proba preko
      drop-in-a: bez kursora posle restarta i na čuvaru
- [x] Kursor za operatera preko RustDesk-a (odluka korisnika 9.12.2026: prikaz pri pomeranju miša): strelica dok se miš
      pomera, dodir je krije, bez pomeranja nestaje posle `General.MouseCursorHideTimeInSeconds` (10 s); softverski kursor
      na svakom računaru (RustDesk ne vidi ravan kursora), `XCURSOR_PATH` samo za cage (strelica kioska iz sistemske teme).
      Proba na .82 (probni build, uinput): dodir stiže kao dodir (ne prikazuje kursor), skrivanje na dodir i posle 10 s;
      korisnik potvrdio preko RustDesk-a. Pravi hardver: proveriti touchscreen (log „Kursor miša“)
- [x] Potrošnja CPU na pravom hardveru — zatvoreno: pravi računar RSBG-DE-XP000224 (produkcija, Celeron J6412, i915, 4.0.18, 23.12.2026): kiosk, cage i Xwayland crtaju preko GPU-a (`renderD128` preko logind sesije, grupa `render` nije potrebna); % jednog jezgra (kiosk + cage + Xwayland): čuvar ~8 %, unos koda ~47 % (kiosk 35 %), dok RustDesk gleda ekran (RustDesk sam do 86 %); 30 fps nije potreban. Ranije: Linux4 (VM bez 3D, 1.–2.12.2026): početni ekran ~1 % jezgra; stranica
      sa animacijom (unos šifre) ~90 % (kiosk 51–72 %, Xwayland i cage po ~17 %), jer se crta softverski (Avalonia odbija
      llvmpipe; `toppos` nema grupu `render`). Na pravom računaru izmeriti, pa po potrebi grupa `render` (GPU) i 30 fps
      animacija; proba `tools/proba-install.sh` (i deinstalacija) na VM-u bez Agenta
- [x] RustDesk slika na pravom računaru — zatvoreno: radi na Test111 (9.12.) i na RSBG-DE-XP000224 (23.12.), oba i915 sa GPU iscrtavanjem cage-a. Ranije: na VMware-u sa GPU iscrtavanjem cage-a RustDesk-ovo DRM hvatanje ne radi („waiting
      for image“, `.74` 2.12.2026), pa `kiosk-session.sh` za `vmwgfx` crta softverski. Na pravom računaru (posle
      podešavanja RustDesk-a iz portala, sa sesijom `toppos`) proveriti sliku; ako je nema, odluka: softverski svuda ili
      podešavanje u config-u. Meriti zajedno sa CPU-om. Na VM-u i sa `pixman`-om slika povremeno treperi (RustDesk
      `encode fail: no valid frame` na ~1,5 s), prihvaćeno kao ograničenje VM-a bez 3D (bez guest tools-a). Na `.74` posle izdanja 4.0.4 ukloniti privremeni drop-in
      `toppos-kiosk.service.d/50-pixman-vmware.conf` (postavio ServiceAgent)
- [x] ISO iz `.deb` izdanja (`95cb702`, `0cee575`): kiosk sa ISO-a kao paket (apt iz lokalnog repozitorijuma, `postinst` →
      `install.sh --deb`), dpkg od prve instalacije zna verziju; uz to `--agent`, `--ssh-kljuc`/`--servisna-prava`,
      `--rustdesk` (servis postavljen, ne uključen — podešava Agent) i `systemd-timesyncd` (`d28efb8`). Proba na VM-u
      192.168.0.74 2.12.2026: 4.0.3 + agent 1.4.27 + RustDesk 1.5.3, instalacija i podešavanje kroz portal prošli. Rezerva
      `WLR_RENDERER=pixman` (`fedd363`) na tom VM-u nije bila potrebna (proverena lažnim cage-om)
- [x] Deinstalacija (dogovor sa Agentom 29.11.2026): `/opt/toppos-kiosk/uninstall.sh`, konfiguracija i stanje ostaju,
      zavisnosti `apt-mark manual` (`doc/info/deploy-linux.md`); E2E kroz portal i Agenta 1.4.21 na Kiosk4 30.11.2026 prošao
      (`uninstall.sh` OK, izlaz kiosk-a 0,2 s)

### F6 — Pilot (2–3 nedelje)
- [x] Sva četiri tipa kontrolera, POS, barkod, gašenje, nestanak struje — provereno na pravom uređaju (F0b, korisnik 23.12.2026); PenPOS/ESIR se ne koristi
- [ ] Pun E2E, višednevni burn-in

### F7 — Prelazak Windows flote na v4 — OTKAZANO 1.12.2026
Odluka korisnika (ServiceAgent ODL-068): v4 samo za Linux; Windows flota prelazi zamenom računara, ne nadogradnjom na v4.
Stavke ispod ostaju samo kao zapis prvobitnog plana.

- [ ] Windows implementacije platformskog sloja kompletne (kanal ka Agentu sa SID proverom, kraj sesije)
- [ ] Windows regresija: proveriti da li postojeći FlaUI harness iz v2 radi nad v4 (Avalonia podržava UI Automation
      i `AutomationId` — neprovereno); ako radi, uporedni E2E v2 vs v4
- [ ] Instaler: InnoSetup iz v2 prilagođen v4; nadogradnja v2 → v4 na postojećim instalacijama (stanje, redovi
      potvrda, konfiguracija)
- [ ] Pilot na jednom Windows paketomatu, zatim postepeno ostali
- [ ] v2 prelazi na „samo ispravke grešaka"

### Backlog — v4 samo za Linux (posle otvorenih poslova)
Odluka korisnika 1.12.2026: v4 se gradi, isporučuje i testira samo za Linux; Windows build v4 ne treba ni za probu.
Spisak izmena je pripremila ServiceAgent sesija čitanjem repoa (Obsidian `Biz/TopPos/ServiceAgent/backlog/v4 samo za
Linux — izmene u v4 (plan).md`); redosled bira v4. Odgovori korisnika 1.12.2026:
- **Testovi jezgra i dalje prolaze i na Windows hostu** (brza zaštita na razvojnoj mašini dok se Windows kôd uklanja);
  E2E samo na Linux VM-u.
- **Izdanje i dalje sa Windows mašine** (`deploy/build-release.ps1`, Git Bash za `publish.sh`), samo bez Windows paketa.

Stavke (pregled; proveriti pre rada):
- [ ] Dokumenti: `AGENTS.md`, `CLAUDE.md`, `README.md`, `doc/info/release.md`, `doc/info/e2e.md` — samo Linux
- [ ] Izdanje: `deploy/windows/` obrisati; `build-release.ps1` bez Windows grane (`-SkipWindows` ukinut);
      `tools/TopPos.Release` samo `linux`
- [ ] Platformski sloj: `src/TopPos.Platform/Windows/*` i Windows grane u `PlatformServices` (sloj ostaje); `System.IO.Ports`
      u `TopPos.Platform`, `VideoLAN.LibVLC.Windows` i `VlcWindows*IncludeFiles`
- [ ] Uređaji: ECR VID/PID preko Windows Registry → `/dev/serial/by-id`; detekcija bez Windows poređenja imena porta
- [ ] Kanal: named pipe transport i SID provera; `TopPos.Agent.Contracts` se NE dira (`PipeName` ostaje zbog v2); u v2
      ugovoru („Transport na Linuxu“, „Odgovor kioska“) red da v4 radi samo na Linuxu — uz potvrdu korisnika
- [ ] Testovi: FlaUI/Windows E2E, `run-e2e.cmd`, com0com, `net10.0-windows`, `WindowsFact` testovi Windows implementacija;
      simulatori ostaju na Windows hostu (Kiosk4 ih koristi sa 192.168.0.10)
- [ ] Provera: build i testovi na Linuxu i jezgro na Windows hostu; izdanje pravi samo `…_linux.zip`;
      `rg -i "windows|win-x64|IsWindows|NamedPipe|FlaUI|com0com"` — ostaje samo namerno

## 7. Procena

Jedan iskusan programer koji zna projekat; čovek-nedelje odvojene od kalendara.

| Deo | Čovek-nedelje |
|---|---|
| F0 proba | 4–5 |
| F1–F6 (Linux u produkciji) | 19–27 |
| **Ukupno do Linux produkcije** | **~23–32** |
| Kalendarski (čekanje hardvera, Agent strane, pilot) | **~6–8 meseci** |
| F7 Windows flota na v4 | +3–5 (kalendarski +1–2 meseca, zavisi od tempa prelaska flote) |

- **Nije uključen ServiceAgent za Linux** — uslov za produkciju.
- Ubrzanje uz AI alate nije ugrađeno u procenu.
- Za poređenje: XPF put po Codex-u 14–20 čovek-nedelja (4–6 meseci) + licenca, ako XPF proba prođe.

## 8. Rizici

1. **ServiceAgent** — bez njega nema daljinskog upravljanja ni nadogradnje.
2. **PenPOS/ESIR na Linuxu** — nepotvrđena zavisnost fiskalizacije. Rešeno 23.12.2026: PenPOS/ESIR se ne koristi ni na jednom paketomatu (korisnik).
3. **Dva koda dok traje prelaz** — ispravke se prenose ručno (`PORTED_FROM.md`) do F7; što ranije F7, to kraće.
4. **Kiosk na Linuxu** — touch, rotacija, zaključavanje, daljinska podrška.
5. Serijski uređaji — drajveri USB adaptera, ponovno povezivanje.
6. **Gašenje na Windows-u u Avaloniji** — redosled iz v2 (51f479b) mora da se dokaže iznova.

## 9. Review (Codex, 9.11.2026)

Prihvaćeno svih 15 nalaza; ništa nije odbačeno. Nalazi 6, 8 i 14 se oslanjaju na spoljnu dokumentaciju koja nije
posebno proverena.

| # | Nalaz | Gde u planu |
|---|---|---|
| 1 | Izdvajanje jezgra teže od 2 nedelje (`UserControl` u `IWorkflowHost`, WPF tipovi u ViewModel-ima) | sekcija 2, F0 |
| 2 | ECR registry/`hwid` nije bloker (Ingenico, V3) | sekcija 3.9 |
| 3 | `SerialClient` već čita preko `ReadAtLeastAsync` | sekcija 3.8 |
| 4 | Configurator `ToLower()` i COM1–COM25 | sekcija 3.10 |
| 5 | Putanje i stanje pre UI porta | sekcija 3.5 |
| 6 | .NET 9 kraj podrške, `git.exe` u build-u | sekcija 1, 2, F0 |
| 7 | Storyboard ~8, ne 51; `BoxCubeAnimation` nije na `dev`; `LanguageManager` neutralan | sekcija 2 |
| 8 | Prednost Avalonie nad XPF nije dokazana | sekcija 4, ishod F0 |
| 9 | Pogrešne pretpostavke o testovima | sekcija 2, F4 |
| 10 | Proba mora da pokrije touch, Home, kiosk, daljinsku podršku | F0 |
| 11 | Dogovor sa Agentom od početka | sekcija 3.1, F0, F2 |
| 12 | Potpis i manifest za mešanu flotu | F5 |
| 13 | Fiskalizacija nije bila pokrivena | sekcija 3.11, F0, F6 |
| 14 | Opseg named mutex-a na Unix-u | sekcija 3.4 |
| 15 | Zbir faza nije bio tačan | sekcija 7 |

Dodatno pitanje o GUI opcijama: Codex dodao Uno, Photino, Electron.NET, Qt, Flutter, Slint i strategiju „WPF ostaje
na Windows-u"; osnovna preporuka nepromenjena. OpenMaui razmotren naknadno i odbačen (sekcija 4).

## 10. Ishod F0a (9.11.2026)

F0a = tok primaoca na Windows-u i Linux VM-u (Debian 12, KDE Wayland) sa v2 simulatorima. **F0b (ciljni uređaj) još nije
rađen** — zaključci o touch-u, kiosk sesiji i pravom hardveru čekaju njega. Detalji i dokazi: `tasks/todo.md` (Review).

### Radilo direktno (Avalonia Free)

- Svih 7 stranica toka primaoca (Start, šifra + `NumericKeypad`, telefon, plaćanje, fiskalni QR, vrata, poruke), izbor
  jezika, koraci; brend DailyExpress iz v2 `theme.xaml` bez izmena. Uporedni snimci sa v2 (1280×800): raspored, veličine,
  boje i tekstovi isti; razlika je font (Inter umesto Segoe UI) i pomeraj sadržaja od ~12 px.
- Animacije (strelica, zoom, spinner, linija QR koda, uvećanje dugmeta) kao Avalonia animacije; `BoxShadow` umesto
  `DropShadowEffect`.
- Home ugašen tokom plaćanja i preuzimanja — uživo na obe platforme (stanje dugmeta preko UIA/AT-SPI). Kratak i dug
  pritisak (`PressBehavior`, pointer događaji i tajmer) proveren samo Headless testovima: UIA `Invoke` i AT-SPI `doAction`
  zaobilaze pointer, pa stvaran miš/touch nije proveren (F0b).
- Gašenje: SIGTERM (`PosixSignalRegistration`) i kraj Windows sesije (`WM_QUERYENDSESSION` → `ShutdownRequested`) sa
  završnim upisom pre odgovora, kao v2 51f479b. Windows je proveren porukama koje sistem šalje pri odjavi
  (`WM_QUERYENDSESSION`/`WM_ENDSESSION` svim prozorima procesa), ne pravom odjavom — rizik 6 iz sekcije 8 skoro zatvoren.
- `AutomationId` se vidi na **obe** platforme: Windows UI Automation (`InvokePattern`) i Linux AT-SPI (`accessible_id`,
  `doAction`), bez instalacije i bez plaćenog paketa. Ceo tok i svi POS scenariji su na oba sistema vođeni iz skripte —
  osnova za E2E (F4 „AT-SPI ili sopstveni hook“ → AT-SPI radi).
- Avalonia.Headless testovi sa snimcima ekrana rade i na Linuxu bez displeja (CI).
- CI (ubuntu + windows) zelen; testovi: Windows 571 + 12 UI, Linux 573 + 12 UI.

### Radilo zaobilazno

- **Niti:** jezgro iz v2 menja ViewModel-e sa pozadinskih niti; obaveštenja prikazu idu kroz `UiThread.Raise` (UI nit).
- **Zvuk:** LibVLCSharp (LGPL-2.1, dinamičko povezivanje) umesto Avalonia Pro Media Player-a; na Linuxu resolver za
  `libvlc.so.5` (paket `libvlc5`, bez `libvlc-dev`).
- **Razlike WPF → Avalonia nađene u radu:** PNG sa DPI ≠ 96 se ne skalira; `OnExplicitShutdown` ne gasi proces na
  zatvaranje prozora (`OnMainWindowClose`); vezan `IsVisible` bez `DataContext`-a je `true`; podrazumevana vrednost
  svojstva ne prolazi kroz `OnPropertyChanged`. WPF crteži (`DrawingImage`) konvertovani skriptom.
- **Linux greške u kodu iz v2**, nađene tek na Linuxu: `SerialClient` vrti petlju bez pauze kad port ne može da se otvori
  (isto u v2 kad je COM zauzet — preneti u v2), rekurzija `WriteAsync` van Windows-a, ECR log sa `\` putanjama.

### Nije rešeno besplatnim paketom

- Ništa. Plaćeni paketi (Pro, XPF) nisu bili potrebni.

### Otvoreno za F0b i dalje

- Ciljni uređaj: touch (kratak/dug), kiosk sesija (`cage`/X11, autologin, rotacija prikaza i touch-a), daljinska podrška,
  serijski kontroler na `/dev/serial/by-id` (`dialout`), pravi POS (`/dev/ttyACM*`), PenPOS/ESIR, systemd gašenje,
  isključen sleep (VM: KDE ga je uspavao posle 15 min), oporavak ZLG modula posle naglog prekida, `linux-x64` publish.
- Agent: identitet procesa na Linuxu (`boot_id` + `starttime`), Unix socket — dogovor u F2.
- „Light“ simulatori bez GUI-ja za E2E, usklađeni sa v2 (odluka korisnika 9.11.2026: na kraju F0a).

### Tempo i procena ostatka

F0a je urađen za **jedan radni dan** (9.11.2026, ~8 h: commit-i 15:51–23:09), uz Claude Code i Codex pregled svake
izmene, a provere uživo uz korisnika i sesiju na VM-u. Plan je za ceo F0 predviđao 4–5 nedelja bez ubrzanja AI alatima
(sekcija 7).

Tempo nije linearno prenosiv: preneta je jedna, najčistija putanja, a veliki deo ostatka zavisi od hardvera, Agent strane
i pilota, koji se ne ubrzavaju. **Gruba procena iz tempa F0a — potvrditi posle F0b i F1:**

| Deo | Ranije (čovek-nedelje) | Iz tempa F0a (čovek-nedelje) | Zašto |
|---|---|---|---|
| F0 (F0a + F0b) | 4–5 | ~1 | F0a jedan dan; F0b kiosk sesija na uređaju, kalendarski čeka hardver |
| F1 ostatak jezgra | 2–3 | ~1 | kopija iz v2 kao u F0a (jezgro + 30 test fajlova za ~1 h) |
| F2 platforma + Agent | 2–3 | 1–2 | zavisi od Agent strane |
| F3 UI + alati | 7–10 | 2–3 | 7 stranica × 1 layout za ~2 h; ostaje 6 layouta, brendovi, alati |
| F4 testovi | 3–4 | 1–2 | AT-SPI i UIA dokazani |
| F5 isporuka | 3–4 | 2–3 | potpis, manifest, nadogradnja — dogovor sa Agent/server stranom |
| F6 pilot | 2–3 | 1–2 | rad uz pilot; trajanje određuje kalendar (2–3 nedelje) |
| **Ukupno do Linux produkcije** | **~23–32** | **~9–14** | samo radni napor, bez čekanja |
| F7 Windows flota | 3–5 | 2–4 | regresija, instaler, postepen prelazak |

Kalendarski rok i dalje određuju hardver, ServiceAgent za Linux (nije u proceni) i pilot.

### Predlog odluke

**Nastavak sa Avalonia Free (opcija A)**, bez Pro paketa i bez XPF probe: tok primaoca radi na obe platforme sa istim
kodom, a nijedna prepreka nije tražila plaćeni paket. Uslov: F0b na ciljnom uređaju potvrdi touch i kiosk sesiju.

## 11. Ishod F1 (26.11.2026)

F1 = svi tokovi osim primaoca, preneti iz v2 (`0029647`) istim postupkom kao F0a: aktivator i ViewModel kopirani sa što
manje izmena, Avalonia stranica po v2 `*LandscapeLayout.xaml`, isti `AutomationId`. Plan po koracima i dokazi:
`tasks/todo.md` (F1). **Pun E2E na Debian VM-u prošao** (26.11.2026, `0b60b19`: 150 testova, 139 prošlo, 0 palo,
11 preskočeno — 9 sa pravim mišem, koji AT-SPI/Wayland ne podržava, i 2 za kraj Windows sesije, F7; ~65 min).
**Pun E2E na Windows VM-u** (26.11.2026, posle `0b60b19`: 152 testa, 149 prošlo, 1 palo, 2 preskočena za F7; ~100 min).
Pad je u alatu testa, ne u kiosku: UIA nije pročitao naslov tek prikazanog prozora u roku, a čitanje je bilo van
ponavljanja (ispravljeno u `UiaKioskUi.AttachAsync`; isto je u v2).

### Urađeno

| Korak | Commit | Šta |
|---|---|---|
| 1. Prijava kurira | `ab5536d`, `45bbb69` | ručna i barkodom, dostupnost sanduka, pitanje o isteklim paketima; kod kurira maskiran u logu |
| 2. Istekli paketi (kurir) | `b125154` | pitanje, vrata, skeniranje |
| 3. Ostavljanje (kurir) | `13cb683`, `69bbb38` | ostavljanje, neuspela potvrda, ulaz u kurirski tok sa Start-a; E2E kurira iz v2 |
| 4. Ostavljanje (pošiljalac) | `cd660a9` | dugme „Ostavi paket“ po konfiguraciji; E2E pošiljaoca iz v2 |
| 4a. Ispravke nasleđene iz v2 | `1064469`, `d3e4d2a` | kodiran upit ka serveru, Home bez trke, odustajanje bez 200 ms, poruka pri otvaranju vrata |
| 5. Servis i preuzimanje na zahtev Agenta | `84548f0`, `0b60b19` | logika, ekrani i testovi iz v2 **bez transporta**; ispravke Agenta iz v2 `8a42c1d` |

Testovi: Windows 1035 + Release build, Linux 859 + 42 UI (F0a: 571 + 12 i 573 + 12). Svaki korak: test aktivatora sa
lažnim hostom, `ViewRenderTests` za nove stranice, Codex pregled (1–2 prolaza).

### Odstupanja od plana

- **Transport ka Agentu prešao u F2.** Logika Agenta (obrada komandi, dnevnik operacija, servisna sesija, preuzimanje na
  zahtev, gašenje) ne zavisi od transporta i preneta je u F1; named pipe (Windows) i Unix socket (Linux) idu u F2. Ugovor
  „Transport na Linuxu“ je prihvaćen i upisan u v2 26.11.2026 (`status: prihvaćen, izvedba v4 F2`).
- **Ispravke u oba smera.** Codex pregledi prenetog koda našli su greške koje postoje i u v2 (trke klika, Home, kodiranje
  upita, servisna sesija, `RequestId`, poruka pri otvaranju vrata). Po odluci korisnika ispravljane su u v4 pa prenete u v2
  (`06a754f`, `a12b8dd`), odnosno u v2 pa prenete u v4 (`8a42c1d` → `0b60b19`). v2 pun E2E posle `a12b8dd`: 180/180.

### Otvoreno

- De-test: ručna prijava kurira sa `;` poslatim kao `%3B` (korisnik).
- Odloženo po odluci korisnika: kartica kurira skenirana na ekranu za paket ide u log u celini; DEBUG prečica F11 (unos
  barkoda) — za ručnu probu postoji `/_sim/barcode`.
- Paket za v2 (ispravke nađene u v4; spisak poslat v2 27.11.2026, izvodi se odjednom kad se završi v4): trka
  `StopAsync`/`DisposeAsync`, port u `OpenDoorOnceTests`, prazan `OperationJournalFolder`, nestabilan test pretplate,
  naslov prozora i Win32 omotač u E2E, test klijent (izlazni kodovi, rokovi, `--watch` uz `--request-id`), servisna
  sesija dok je paketomat van funkcije; brisanje logova starijih od 90 dana (`LogRetention`, 29.11.2026: v2 `Logs\` i
  `Log\` ECR-a rastu bez granice); `ShutdownApplication` prihvaćen i u Idle (30.11.2026: uz kvar vrata od pokretanja
  kiosk ne izlazi iz Idle, pa je gašenje bilo odbijano unedogled; Home ne napušta Idle). Uz to izmeniti ugovor
  `ShutdownApplication.md` (v2, još nije urađeno): tabela „Stanje kioska“ — `Idle` uz `Ready` ide na rezervaciju, `NotReady`
  samo `Initializing`; rezervacija i u Idle. Upozorenja build-a (30.11.2026, isti kod u v2): `IAsyncCommand.Execution`
  nullable, nekorišćeno `valid` u ECR porukama, `PosClient` podsekcije POS-a proverene u konstruktoru i null poruka ECR-a
  se ne prikazuje, `LockerStatusUpdater` bez `.Value`, nekorišćen `JsonSerializationOptions` (PenPos). Zaštita od duple
  naplate (17.12.2026, RSBG-DE-Test111): pre upita za iznos i pre POS naplate provera da li za isti kod (poređenje kao
  broj) čeka nepotvrđena uplata u redu potvrda — tada poruka i Start, bez naplate; autorizacioni kod sa POS-a uz uplatu.
  Red neevidentiranih uplata za Agenta je samo v4 (ugovor `UnrecordedPayments.md`).
  Home i jezik dok paketomat nije u funkciji (26.12.2026): ugašena je samo stranica, a zaglavlje radi kroz poruku o kvaru
  (v2: ceo prozor ugašen); poruka o kvaru i „Inicijalizacija“ prate izabrani jezik.
  Van funkcije od pokretanja kiosk iz Idle prelazi na Start (26.12.2026, .82: u Idle Home, status uređaja i servisne
  sesije nisu radili). Servisni crtež vrata očitana kao zatvorena prikazuje „zatvoreno“ (26.12.2026, `b93f2e5`).
  Ove tri ispravke i `IsKioskInputEnabled` uz servisnu sesiju urađene su u v2 odmah, van paketa (26.12.2026,
  v2 dev `c8dd99a`, `ee01f7e`).
  Otpornost dnevnika operacija na kvar diska (27.12.2026): oznaka nepotvrđenog početka (`StartPending`, posle restarta
  `OutcomeUnknown`), rokovi od prihvatanja u workflow-u, otvaranje bez svog zapisa iz zapisa sesije, Agent vidi samo
  upisano na disk uz ponavljanje upisa, izuzetak upita → `NotReady`. Codex nalazi za `38a4e19` (rok od 25 s i u guard-u,
  odbijen početak bez čitanja vrata, sesija bez rezultata dok je workflow ne prihvati) v2 prenosi pre 1.4.11 ako stigne.
- Iz F0, i dalje otvoreno: testovi iz v2 koji zavise od WPF `Dispatcher`-a (`OpenDoorOnceTests`, `NcuStaleResponseTests`,
  `LockControllerShutdownTests`, `KioskStatusSourceTests`).

### Tempo i procena

F1 je urađen za **oko dva radna dana**: koraci 1–5 25.11.2026 (17:49 – 00:05), prenos ispravki iz v2 26.11.2026. To
uključuje Codex pregled svakog koraka i tri paketa ispravki prenetih između v2 i v4. Procena iz tempa F0a (~1
čovek-nedelja) je potvrđena, sa rezervom: veći deo vremena je otišao na pregled i ispravke nasleđenih grešaka, a ne na
sam prenos.

F2 je urađen za **oko dva radna dana** (26–27.11.2026): transport na oba sistema, test klijent, E2E scenariji Agenta na oba
VM-a, servisna sesija van funkcije i Codex pregled svakog koraka.

| Deo | Iz tempa F0a (čovek-nedelje) | Posle F1 i F2 | Zašto |
|---|---|---|---|
| F1 ostatak jezgra | ~1 | ~0,5 (stvarno) | pun E2E prošao na Debianu i Windows-u |
| F2 platforma + Agent | 1–2 | ~0,4 (stvarno) | transport na oba sistema, test klijent i E2E za dva radna dana; Linux Agent nije u proceni |
| Ostale faze | bez promene | bez promene | F1 i F2 ne daju nov podatak za UI, isporuku i pilot |
| **Ukupno do Linux produkcije** | **~9–14** | **~7,5–12** | samo radni napor, bez čekanja |

Kalendarski rok i dalje određuju hardver (F0b), ServiceAgent za Linux i pilot.

## 12. Ishod F3 (28.11.2026)

F3 = kiosk u svih 6 layouta v2 i svih 8 brendova, 1:1 kao v2 (odluka korisnika 27.11.2026: za svaki v2 layout jedan
`.axaml`, izbor po veličini prozora kao v2, spajanje tek posle F7). Plan po koracima i dokazi: `tasks/todo.md` (F3).
**Pun E2E na rezolucijama flote prošao na oba VM-a** (28.11.2026, `9d0f539`): 1280×800 i 600×1024 — Windows 187/187
(2 preskočena, F7; 1 h 33 min i 1 h 38 min), Debian 173 prošlo, 0 palo, 14 preskočeno (12 pravi miš, 2 F7; 1 h 19 min).
Pre toga na `6b9f644` (1024×768): Windows 177/177, Debian 163/0/14. U tragu svakog testa sa kiosk-om je veličina prozora.

### Urađeno

| Korak | Commit | Šta |
|---|---|---|
| 1–2. Izbor layouta, glavni prozor | `cd1f219` | `ScreenLayout.FromSize` (pravila v2), `LayoutContent`; glavni prozor u 6 layouta, DEBUG rotacija |
| 3–4. Stranice u svim layoutima | `1051e47`, `6b9f644` | 18 stranica, 102 layouta iz v2; tekst staje na 1280×800, 1024×768 i 600×1024 uz font Inter |
| 5. Brendovi | `19fdb4a` | sve stranice u 8 brendova bez grešaka povezivanja; tekstovi i logo brenda |
| Čekanje na Windows-u | `2026f41`, `86b2bda` | `new LibVLC` na UI niti 11,5–13,5 s u VM-u → samo plugin-i za mp3, plejer u pozadini; do početne stranice 19,7 → 8,0 s, pun krug 2 h 14 min → ~1 h 35 min |
| 6. E2E na ekranima flote | `9d0f539` | `TOPPOS_E2E_SCREEN=ŠIRINAxVISINA`; Windows `check-screen.ps1` je poštuje |

Testovi: UI (Avalonia Headless) 1817 na Windows-u i Linuxu (F2: 43) — svaka stranica u svakom layoutu i brendu, tekst
na ekranima flote (sr/en), bez grešaka povezivanja; jezgro Linux 963 (10 preskočeno). Codex pregled: koraci 1–5 i
ispravka LibVLC-a.

### Odstupanja od plana

- **Alati se ne prenose.** LockerSimulator i ServerSimulator sa GUI-jem (odluka 28.11.2026): razvoj je na Windows-u,
  kiosk u Linux VM-u se povezuje na v2 GUI simulatore preko mreže, serijski uređaji na Linuxu preko v4 simulatora bez
  GUI-ja (pty). Configurator (odluka 28.11.2026): na Linux paketomatu kiosk je jedina GUI aplikacija, konfiguraciju menja
  portal. Alati za Linux posle kioska; Technician na kraju (seli se u Locker Station Services).
- **Pregled flote suzio proveru** (ServiceAgent baza, 28.11.2026, 458 aktivnih): brendovi Posta 265, DailyExpress 113,
  TopPos 79 (ostalih 5 se ne koristi); 1280×800 447 (97,6%), 600×1024 uspravno 5 (DailyExpress), 1024×768 1, 1920×1080
  1; skaliranje svuda 1. Pun E2E je zato pušten na 1280×800 i 600×1024; svi layouti i brendovi su u UI testovima.
- **Razlike od v2** (odluke korisnika, idu u paket za v2): Start ima „Ostavi paket“ u svim layoutima, CourierPickupPrompt
  bez `ShowGridLines`; font Inter (širi od Segoe UI) uz ispravke layouta gde tekst nije stajao na 600×1024.

### Otvoreno

- Test kontakta u podnožju po brendu — traži `MainWindowViewModel` u UI testu (F4).
- Gašenje dok kiosk na startu čeka uređaje ili zvuk (odloženo iz F2 koraka 5).
- Korisnik: brendovi koji se ne koriste (CityExpress, EuroExpress, Ananas, MNM, XExpress) — ostaju ili se uklanjaju;
  paketomat RSBG-DE-XP000217 javlja 1024×768 (proveriti); CityExpress naslov „Napomena“ slabo vidljiv (boje iz v2).
- E2E šablon klijenta je i dalje 1024×768; glavni layout flote (1280×800) traži `TOPPOS_E2E_SCREEN` ili veći ekran VM-a.
- Linux ServiceAgent rezoluciju još ne javlja (za izveštaj portala, kad flota pređe na Linux).

### Tempo i procena

F3 je urađen za **oko jedan i po radni dan** (27.11.2026 uveče – 28.11.2026), od čega je velik deo bio čekanje na pune
E2E krugove. Ubrzalo je to što su razlike među v2 layoutima male (prenela su ih 4 agenta paralelno) i što alati otpadaju.

| Deo | Posle F1 i F2 | Posle F3 | Zašto |
|---|---|---|---|
| F3 UI + alati | 2–3 | ~0,3 (stvarno) | alati se ne prenose; alati za Linux posle kioska, nisu u proceni |
| Ostale faze | bez promene | bez promene | |
| **Ukupno do Linux produkcije** | **~7,5–12** | **~6–9** | samo radni napor, bez čekanja |

Kalendarski rok i dalje određuju hardver (F0b), ServiceAgent za Linux i pilot.

## 13. Ishod F4 (28.11.2026)

F4 = testovi koji su nedostajali posle F0–F3. Većina stavki iz plana urađena je usput (čisti testovi, platformski IPC,
UIA i AT-SPI, SIGTERM, pty umesto `socat`); F4 je dodao ono što je ostalo. Plan po koracima i dokazi: `tasks/todo.md` (F4).
**Pun E2E prošao na oba VM-a** (28.11.2026, `ad89cff`, 1280×800): Windows 188/188 (2 preskočena, F7; 1 h 32 min),
Debian 188/188 (2 preskočena, F7; 1 h 20 min) — na Linuxu više nijedan test ne preskače pravi pritisak (ranije 12–14).

### Urađeno

| Korak | Commit | Šta |
|---|---|---|
| Šablon E2E | `8b8ab4a` | klijent 1280×800 (glavni layout flote); `TOPPOS_E2E_SCREEN` ostaje za 600×1024 i 1024×768 |
| 1. Testovi iz v2 | `e853577` | `DepositDecisionViewModelTests` (v2 `a12b8dd`), `BarcodeScanTrackerTests` (v2 `06a754f`) |
| 2. Glavni prozor u UI testu | `e853577` | pravi `MainWindowViewModel` × 6 layouta × 8 brendova: layout, početna stranica, kontakt brenda vidljiv i ceo; našao kontakt koji ne staje na 800×600 (LandscapeSmall, ispravljeno) |
| 3. Gašenje tokom pokretanja | `69572f2` | SIGTERM prijavljen od početka; pokretanje se prekida posle svakog čekanja na uređaje i zvuk; E2E dok kiosk čeka PenPOS |
| 4. Pravi pritisak na Linuxu | `ad89cff` | virtuelni touchscreen preko `/dev/uinput` (`tools/install-e2e-touch.sh`), dodir u centar elementa po AT-SPI koordinatama |

Testovi: UI (Avalonia Headless) 1866 na Windows-u i Linuxu (F3: 1817); jezgro Linux 973 (10 preskočeno). UI testovi
sada vraćaju dispečer i čekaju pozadinski posao ViewModel-a (inače je pozadinska nit dirala dispečer sledećeg testa).
Codex pregled: koraci 1–5.

### Odstupanja od plana

- **Pravi pritisak na Linuxu je dodir, ne miš** (odluka 28.11.2026): bliže touchscreen-u paketomata; traži jednom
  `sudo tools/install-e2e-touch.sh` na VM-u i jedan ekran na (0,0).
- **Test gašenja tokom pokretanja** pokriva čekanje na PenPOS (najduže, do 30 s); čekanje skenera, POS-a i zvuka ima
  istu proveru, ali bez posebnog E2E-a.

### Otvoreno

- Windows: proces izlazi 4–8 s posle završnog upisa, bez loga između (postojalo i pre F4; com0com, nit u prvom planu ili
  LibVLC) — F7.
- Pravi touch na ciljnom uređaju (kratak i dug pritisak, rotacija dodira za 600×1024) — F0b.
- Zahtevi Linux agenta (F5): izlazni kod `ShutdownApplication` za systemd i ostalo iz sekcije 6 (F5).

### Tempo i procena

F4 je urađen za **oko jedan radni dan** (28.11.2026), uključujući dva puna E2E kruga.

| Deo | Posle F3 | Posle F4 | Zašto |
|---|---|---|---|
| F4 testovi | 1–2 | ~0,2 (stvarno) | većina urađena usput u F0–F3 |
| Ostale faze | bez promene | bez promene | F5 dobija manje zahteve Linux agenta |
| **Ukupno do Linux produkcije** | **~6–9** | **~4,5–7** | samo radni napor, bez čekanja |

Kalendarski rok i dalje određuju hardver (F0b), ServiceAgent za Linux i pilot.