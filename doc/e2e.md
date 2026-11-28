# E2E testovi

Pravi kiosk (`TopPos.Kiosk`) nad simulatorima servera i paketomata (`TopPos.Simulators both`), sa upravljanjem kroz
pristupačnost platforme: Windows — UI Automation (FlaUI), Linux — AT-SPI preko D-Bus-a. Isti scenariji na obe
platforme. Preneto iz v2 `Tests/TopPos.E2E.Tests` (v2 `doc/plan-e2e-ui-testing.md`); šta je preneto i kako se
usklađuje: `PORTED_FROM.md` i `tools/sync-v2-simulators.sh`.

Projekat: `tests/TopPos.Kiosk.E2E.Tests`. Bez `TOPPOS_E2E=1` testovi se preskaču (CI ih gradi, ne pokreće — traže
otključan desktop).

## Pokretanje

| Platforma | Komanda |
|---|---|
| Windows | `run-e2e.cmd` |
| Linux | `./run-e2e.sh` |

Skripta prvo pušta testove jezgra kioska (ako padnu, E2E se ne pokreće), gradi rešenje (Debug) i pušta E2E sa
izveštajem u `TestResults/E2E` (HTML i TRX). Dodatni argumenti idu u `dotnet test`, npr.
`--filter "FullyQualifiedName~RecipientPaymentTests"`. Ceo skup traje oko 1 h na Linuxu (Debian VM, 26.11.2026: 150 testova, E2E deo 63 min);
najduže su klase plaćanja, redova potvrda i neuspele potvrde ostavljanja (mnogi scenariji namerno čekaju istek od 20–30 s).

## Preduslovi

**Windows**
- com0com parovi: skener COM18 (kiosk) ↔ COM19 (simulator), POS COM20 ↔ COM21; za `SerialControllerTests` i COM22 ↔
  COM23 (bez njega se ti testovi preskaču). Drugi parovi: `TOPPOS_E2E_SCANNER_PORTS`, `TOPPOS_E2E_POS_PORTS`,
  `TOPPOS_E2E_LOCKER_PORTS` (npr. `COM30,COM31`).
- Otključan desktop; prozor kioska (1280×800 iz šablona, glavni layout flote) mora stati na ekran —
  `run-e2e.cmd` proverava (`check-screen.ps1`). Tokom izvršavanja ne dirati miš i tastaturu.
- Testovi sa pravim mišem (`[RealMouseFact]`, `[RealMouseTheory]`: Home tokom unosa i plaćanja, dug pritisak, promena
  jezika) pomeraju miš.
- Komande Agenta (`AgentPipeTests`, `RemoteServiceTests`, `AgentRecipientPickupTests`): kiosk prima samo LocalSystem, pa
  ih test klijent šalje kroz `psexec -s` — Sysinternals PsExec 2.x na PATH-u i `run-e2e.cmd` iz administratorske konzole.
  Bez toga se ti testovi preskaču.

**Linux**
- .NET 10 SDK na PATH-u; ako je instaliran u `~/.dotnet` (dotnet-install), `run-e2e.sh` ga sam koristi.
- Grafička sesija (X11 ili Wayland) i D-Bus sesija; testovi se puštaju iz terminala te sesije. Harness pri prvom startu
  kioska uključuje pristupačnost u sesiji (`org.a11y.Status.IsEnabled`) i ona ostaje uključena.
- Serijski uređaji idu preko pty parova koje pravi simulator (`KioskPortName`, putanje u `/tmp/toppos-e2e/dev`) —
  com0com nije potreban. `SerialControllerTests` rade.
- Testovi sa pravim mišem: na Linuxu je to dodir virtuelnog touchscreen-a (`/dev/uinput`, put kao sa pravog ekrana:
  kernel → libinput → kompozitor → XWayland → kiosk) na sredini kontrole u koordinatama ekrana (AT-SPI). Jednom, samo u
  E2E VM-u: `sudo tools/install-e2e-touch.sh` (udev `uaccess`: uređaj za korisnika lokalne sesije). Bez toga se ti testovi
  preskaču. Podržan je jedan izlaz sa početkom u (0, 0) i skaliranje 1; veličina izlaza je X11 root (XWayland), a kad se
  razlikuje (XWayland je zaokružuje, npr. 2304 za izlaz 2311) preko `TOPPOS_E2E_TOUCH_SCREEN`.
- ~2 GB slobodno u `/tmp` (`run-e2e.sh` proverava).
- Komande Agenta: kiosk prima samo root, pa ih test klijent šalje kroz `sudo -k -n` (odluka D4). Jednom, kao E2E nalog
  (samo u E2E VM-u; nalog već ima pun sudo, pravilo mu samo uklanja lozinku za ovaj klijent):
  `tools/install-e2e-agent-client.sh` — samostalna kopija klijenta u `/usr/local/lib/toppos-e2e/agent-client` koju menja
  samo root i sudo pravilo bez lozinke samo za nju; ponoviti posle izmene klijenta. Pod sudo klijent sme samo kanal ka
  kiosku tog naloga: izjava i socket se otvaraju pravima pozivaoca, `--layout`, `--result-file` i `--squat` se odbijaju
  (E2E šalje `--layout-text` i čita `--print-result`). Pre svake komande klijent proverava kiosk kao Agent (ugovor
  „Transport na Linuxu“, tačka 4) prema `status.lock` iz sandbox-a. Bez kopije ili pravila ti testovi se preskaču. Socket
  je u `$XDG_RUNTIME_DIR/toppos-e2e-agent/<id>/`.

**Obe platforme:** ne sme da radi razvojna instanca kioska (Windows: mutex `TopPos.Client.WPF.SingleInstance`, isti kao
v2; Linux: `/run/lock/toppos-kiosk.lock`) — harness inače odbija start.

## Kako radi

Svaki test je jedna sesija (`KioskSession`):
1. Brava sesije (`<temp>/toppos-e2e/session.lock`) — jedna sesija u isto vreme, i između runner-a.
2. Sandbox `<temp>/toppos-e2e/<vreme>-<test>/` sa kopijama bin-a simulatora i kioska, bez runtime stanja.
3. `TopPos.Simulators both` na slobodnim portovima, sa `--parent-pid` (ne nadživi test proces); harness čita READY red
   (portovi, serijski portovi kioska).
4. Konfiguracija kioska iz `Config/client.app-configuration.json` sa tokenima (`{{ServerPort}}`, `{{LockerTcpPort}}`,
   serijski portovi...) i izmenama po testu (`KioskOptions`); kiosk se pokreće i čeka se `Page.StartPage` i smirivanje
   loga.
5. Scenario: UI po AutomationId-u (`Page.<Stranica>`, `<Stranica>.<Komanda>`, `Keypad.*`, `Header.*`), simulatori preko
   kontrolnog API-ja (`/_sim/*`), stanje mašine iz loga kioska (`Workflow: A --[T]--> B`).
6. Opšte provere (koordinator, `status.lock`), gašenje procesa. Sandbox testa koji je prošao se briše
   (`TOPPOS_E2E_KEEP=1` čuva sve).

Uredno gašenje kioska: Windows — zatvaranje glavnog prozora (WM_CLOSE), Linux — SIGTERM.

Testovi tokova kojih v4 još nema (kurir, pošiljalac, istekli paketi; kraj Windows sesije) ostaju u fajlovima prenetim
iz v2 sa `[PendingFlow]` i preskaču se bez pokretanja sesije; pomoćne metode tih tokova imaju privremene zamene u
`Scenarios/PendingFlows.cs`.

## Pri padu

U sandbox-u palog testa:
- `e2e-trace.log` — koraci testa sa vremenom (isto ide u izlaz testa);
- `failure.png` (Windows) ili `failure.atspi.txt` (Linux: stablo pristupačnosti — AccessibleId, ime, stanje);
- `client/Logs/log-*.txt` — log kioska (rep ide i u izlaz testa);
- `simulators.log` (stdout/stderr simulatora) i `simulators/Logs/simulators-*.txt` (Debug log, uz prijem i čitanje tela
  svakog zahteva servera).

## Promenljive okruženja

| Promenljiva | Značenje |
|---|---|
| `TOPPOS_E2E=1` | uključuje E2E testove (skripte je postavljaju) |
| `TOPPOS_E2E_KEEP=1` | čuva sandbox i testova koji su prošli |
| `TOPPOS_E2E_SCREEN` | veličina prozora kiosk-a `ŠIRINAxVISINA`, a time i layout (flota: `1280x800` Landscape Large, `600x1024` Portrait Small, `1024x768` Landscape Medium); bez nje 1280×800 iz šablona. Prozor je bez okvira i mora stati u radnu površinu (bez taskbar-a/panela): Windows to proverava `check-screen.ps1`, Linux nema proveru |
| `TOPPOS_E2E_TOUCH_SCREEN` | Linux: veličina izlaza za virtuelni touchscreen `ŠIRINAxVISINA` (uređaj pokriva ceo izlaz; jedan izlaz od (0, 0)); bez nje X11 root (XWayland). Samo kad se razlikuje od root-a |
| `TOPPOS_E2E_SCANNER_PORTS`, `TOPPOS_E2E_POS_PORTS`, `TOPPOS_E2E_LOCKER_PORTS` | Windows: com0com parovi `kiosk,simulator` |
| `TOPPOS_E2E_AGENT_CLIENT` | Linux: test klijent za root (podrazumevano `/usr/local/lib/toppos-e2e/agent-client/TopPos.AgentPipe.TestClient`) |

## Poznata ograničenja

- Testovi sa pravim mišem na Linuxu traže `tools/install-e2e-touch.sh` (inače se preskaču).
- Na Windows-u je jednom (10.11.2026) zahtev harness-a ka simulatoru servera obrađen tek posle 14 s (harness čeka
  10 s); uzrok nije nađen — simulator od tada beleži prijem i čitanje tela zahteva.
- Kraj Windows sesije (WM_QUERYENDSESSION) v4 još ne obrađuje (F7).
