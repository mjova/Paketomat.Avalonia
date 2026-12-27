# Plan čišćenja koda (pregled projekta 9.12.2026)

**Status: urađeno 27.12.2026** (koraci dole; ostalo po odluci iz sekcije 4 ostaje kako jeste). Nastalo 9.12.2026 iz Codex statičkog pregleda na reviziji `ef9d31f` (dole, sekcije 1–3), dopunjeno
zaključcima Claude-a sa kojima se korisnik složio 9.12.2026 (sekcija 4). Radi se uz sledeću izmenu u istim fajlovima, ne
kao poseban posao.

## Koraci (posle odluke korisnika)

- [x] `DeviceDiscovery`: jedna interna metoda umesto `ConfigurationWriter.Resolve` i `DetectionProgram.ResolveDevice`
      (simbolički link do krajnjeg cilja; testovi: obična putanja, lanac linkova, nedostupan cilj)
- [x] `tests/TopPos.Kiosk.E2E.Tests/Infrastructure/AtSpiKioskUi.cs`: obrisati nekorišćenu konstantu `StateEnabled`
- [x] `tests/TopPos.Kiosk.Tests`: jedna `ClosedPort` umesto kopija u `TopPosServiceClientConfirmTests` i
      `TopPosServiceClientRecipientPickupTests`

---

# Codex pregled (9.12.2026, revizija `ef9d31f`)

Dve identične metode za razrešavanje putanje serijskog porta mogu se objediniti u projektu DeviceDiscovery. Za veličinu instalacije najkonkretniji trag je pet binarno identičnih logotipa.

Obuhvat statičkog pregleda je 24 projekta iz `Paketomat.slnx` (14 pod `src`, pet alata i pet test projekata), uz resurse, skripte za izdavanje i instalaciju i CI konfiguraciju. Biblioteka dobavljača POS terminala je izvan obuhvata izveštaja. Proveravani su pojavljivanje i pozivi simbola kroz repozitorijum, tela srodnih metoda, upotreba resursa u prikazima i temama, pravila kopiranja pri izgradnji i sadržaj duplih fajlova. Nalazi su kandidati za zasebne izmene. Build, testovi i profilisanje nisu pokretani. Statička pretraga ima ograničen domet kod refleksije, spoljnog koda i konfiguracije konkretne mašine.

## 1. Kod koji se ne koristi

| Mesto | Dokaz | Zaključak |
|---|---|---|
| `tests/TopPos.Kiosk.E2E.Tests/Infrastructure/AtSpiKioskUi.cs:26` | Privatna konstanta `StateEnabled` ima samo deklaraciju. | Brisanje pojednostavljuje testni adapter. |
| `src/TopPos.Kiosk.Core/Pages/CourierLockerBoxAvailabilityPage/CourierLockerBoxAvailabilityViewModel.cs:87` | Rezultat `Task.Run(...).ConfigureAwait(false)` se odbacuje. Nema nastavka koji bi koristio to podešavanje. | Ukloniti samo završni `ConfigureAwait(false)`. Zadržati postojeće pokretanje zadatka. |
| `tools/TopPos.Simulators.Server/DoorViewModel.cs:72`, `HttpServer.cs:617,655,779` u istom projektu | `UpdatePackages` pravi skup zauzetih pozicija i za sva vrata postavlja `HasPackage`. U repozitorijumu nema čitanja tog svojstva. HTTP prikaz koristi kolekciju paketa i greške vrata. | Kandidat za uklanjanje izvedenog stanja i oba ažuriranja. Pre izmene javnog modela proveriti spoljne korisnike simulatora. |
| `src/TopPos.LockController.NCU16L/LockStatus.cs:6` | Za javnu klasu `LockStatus` nema pronađenih referenci u kodu repozitorijuma. NCU16L klijent zatvorene brave dobija preko `GetClosedLocksList`. | Niži prioritet. Za uklanjanje je potrebna potvrda ko koristi DLL izvan ovog rešenja. |

## 2. Funkcije koje rade isti posao

| Funkcije i mesto | Šta se poklapa | Predlog |
|---|---|---|
| `Resolve` u `src/TopPos.DeviceDiscovery/ConfigurationWriter.cs:229` i `ResolveDevice` u `DetectionProgram.cs:206` istog projekta | Identična tela prate simbolički link do krajnjeg cilja i vraćaju ulazni port ako nema cilja ili se javi jedan od ista tri izuzetka. | Izdvojiti jednu internu metodu. Proveriti običnu putanju, lanac linkova i nedostupan cilj. |
| `ClosedPort` u `tests/TopPos.Kiosk.Tests/TopPosServiceClientConfirmTests.cs:236` i `TopPosServiceClientRecipientPickupTests.cs:125`, `FreeTcpPort` u `tools/TopPos.Simulators.Server/HttpServer.cs:77` i `tools/TopPos.Simulators.Locker/ControlApiServer.cs:198` | Sve četiri metode otvore lokalni listener na portu 0, preuzmu broj i zatvore listener. Broj je slobodan samo u trenutku zatvaranja. | Objediniti dve kopije unutar test projekta. Deljenje između zasebnih izvršnih projekata donosi malu korist u odnosu na novu zavisnost. |
| Dve metode `Format(TimeSpan)` u `src/TopPos.Kiosk.Core/Pages/RemoteServicePage/RemoteServiceViewModel.cs:374` i `Pages/RecipientRemoteConfirmationPage/RecipientRemoteConfirmationViewModel.cs:186` | Dodatni primer dupliranja pod istim imenom. Ekrani jednako zaokružuju sekunde naviše, ograničavaju rezultat na najmanje nulu i prikazuju ukupne minute. | Jedna funkcija za prikaz odbrojavanja. Proveriti negativno vreme, deo sekunde i prikaz `60:00`. |

## 3. Brzina, memorija i veličina

| Prioritet | Mesto i trošak | Predlog i provera očuvanja ponašanja |
|---|---|---|
| Veličina instalacije | Pod `src/TopPos.Kiosk.Avalonia/Brands` logotipi DailyExpress, EuroExpress, MNM, TopPos i XExpress imaju identičan sadržaj od po 318.549 bajtova. Svaka tema koristi lokalni `logo.png`. Projekat kopira sve brendove u izlaz (`TopPos.Kiosk.Avalonia.csproj:59`). | Četiri kopije zauzimaju 1.274.196 dodatnih bajtova sadržaja fajlova. Ako se logotipi menjaju pojedinačno na terenu, sačuvati lokalnu putanju i mogućnost zamene. Prvo uporediti veličinu arhive i raspakovane instalacije i proveriti nadogradnju kioska sa prilagođenim logom. |
| Veličina ugrađenih resursa | U `src/TopPos.Kiosk.Avalonia/Resources` slike `courier-package-deposit.png` i `courier-pick-up-expired-package.png` identične su bajt po bajt (73.213 bajtova). Projekat uključuje sve PNG slike kroz `AvaloniaResource` na liniji 57. | Ako oba ekrana treba da nastave da dele ilustraciju, usmeriti interne reference na isti resurs. Pre uklanjanja drugog imena proveriti spoljne URI reference i prikaz oba toka. Stvarnu razliku objavljenog paketa izmeriti posle izgradnje. |
| Manji trošak · Linux podešavanje | `deploy/linux/podesi-kiosk.sh:89,107` i `deploy/linux/hw-proba/pokreni-probu.sh:258,276` u petlji tri puta pokreću Python i parsiraju istu konfiguraciju za kontroler, POS i skener. | U svakoj skripti pročitati tri vrednosti jednim procesom. Sačuvati redosled, prazne pozicije, čitanje UTF-8 sa BOM-om i povratni status kod greške. Dobit se odnosi na pokretanje skripte. |
| Nizak prioritet · simulator | `tools/TopPos.Simulators.Server/DoorViewModel.cs:34,41,48,61` formira vrata po redu od 1, a zatim ih za upis, brisanje i čitanje greške traži linearnom pretragom. | Direktan pristup preko indeksa `broj - 1` uz proveru opsega daje konstantno vreme. Sačuvati postojeći rezultat za broj 0 i brojeve iznad kapaciteta. |
| Nizak prioritet · UI | `src/TopPos.Kiosk.Core/Controls/NumericKeypad/NumericKeypadViewModel.cs:41` ponovo pravi `PropertyChangedEventArgs("Item[]")`. | Statičko polje uklanja jednu alokaciju po obaveštenju. U `ViewModelBase.cs:10` već postoji odgovarajući obrazac. Sačuvati ime svojstva i redosled događaja. |

**Predloženi redosled rada.** Početi od privatne konstante `StateEnabled` i duplih metoda u DeviceDiscovery. Za smanjenje instalacije prvo proveriti način zamene logotipa na terenu. Uštede u radu simulatora i skripti imaju smisla kad se sledeći put menja ta komponenta.

## 4. Zaključci (Claude, 9.12.2026 — korisnik se slaže)

Činjenice iz pregleda su proverene i tačne (isti SHA-256 logotipa i ilustracija, `StateEnabled`, tela `Resolve` i
`ResolveDevice`, `ConfigureAwait` na odbačenom zadatku). Korist je mala, a deo predloga se kosi sa pravilima projekta.

**Raditi** (gore „Koraci“): `Resolve`/`ResolveDevice` (kod nastao u v4), `StateEnabled`, `ClosedPort` u testovima kiosk-a.

**Ne raditi:**

| Nalaz | Razlog |
|---|---|
| Pet istih logotipa brendova | Veličina paketa se ne menja: sadržaj .deb-a je xz (prozor 8 MiB), a brendovi su susedni folderi, pa se kopije svode na skoro ništa. Na disku 1,2 MB od preko 100 MB instalacije. Svaki brend ima svoj `logo.png` da se zameni pravim bez izmene koda (verovatno privremeni TopPos logo). |
| Dve iste ilustracije kurira | Dve slike kao u v2, slučajno iste; 73 KB. Spajanje vezuje dva ekrana za istu sliku. |
| Simulatori (`HasPackage`, `FreeTcpPort`, linearna pretraga u `DoorViewModel`) | Fajlovi se preuzimaju iz v2 (`tools/sync-v2-simulators.sh`); izmena u v4 bi se pregazila ili pravila razliku. Ako uopšte, u v2. |
| `LockStatus` (NCU16L), alokacija u `NumericKeypadViewModel`, `ConfigureAwait(false)`, dve `Format(TimeSpan)` | Preneto iz v2 bez izmena koda (`PORTED_FROM.md`). Kozmetika udaljava v4 od v2 i otežava paket ispravki za v2; dobitak je praktično nula. |
| Python tri puta u `podesi-kiosk.sh` i `hw-proba/pokreni-probu.sh` | Skripta se pokreće jednom pri podešavanju; ušteda je delić sekunde. |

Veličinu instalacije pregled ne objašnjava: najveći deo je .NET runtime (~35 MB) i Avalonia/Skia (~10 MB). To rešava
delta nadogradnja (ServiceAgent, `tasks/todo.md`), ne čišćenje resursa.
