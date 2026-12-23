# Plan ispravki skenera i POS terminala (23.12.2026)

**Status: backlog.** Dva nalaza Codex-a od 24.11.2026 (`tasks/todo.md`, odeljak 4 kiosk-a), proverena u kodu 23.12.2026:
nisu ispravljena ni u v4 ni u v2 (v2 `dev` posle `0029647` ima samo maskiranje koda u logu, `542cb79`). Korisnik je tražio
predlog; radi se posle otvorenih stavki, redom po backlog-u. Obe ispravke idu i u paket za v2.

Pravilo: **`TopPos.ECR` se ne menja** (odluka iz v2, 8.10.2026: biblioteka dobavljača). Ispravke su samo u našem kodu
(`BarcodeScannerClient`, `PosClient`), kao već postojeća zaobilaženja u `PosClient` (brisanje `readResult` preko
reflection-a, jedna transakcija u isto vreme).

## 1. Skener: provera prisustva (`BarcodeScannerClient.CheckPresence`)

### Činjenice iz koda

- Pozivi: startna provera u `KioskHost` (rok 10 s, pre `AcceptBarcodes`), prozor statusa uređaja (`DeviceStatusViewModel`,
  dug pritisak na Home, dok skener prima barkodove) i detekcija uređaja (`SerialProbes`, svoj klijent).
- `EnterCommandMode` otkaže prijemnu petlju (`_ctsAcceptBarcodes.Cancel()`) i odmah postavi `_taskProcessIncomingBarcodes = null`,
  ne čekajući da se petlja završi. Petlja je u tom trenutku u `SerialClient.Read` → `_receivePipe.Reader.ReadAsync`.
- `SendReceive` odmah piše GRDDUR i zove `Read` nad istim `PipeReader`-om. Ako stari `ReadAsync` još nije izašao,
  `PipeReader` baci `InvalidOperationException` („Reading is already in progress“), `SendReceive` je ne ponavlja, a
  `CheckPresence` vrati `false`: **ispravan skener prijavljen kao nepovezan** (prozor statusa).
- Kad provera bude otkazana ili istekne posle slanja GRDDUR, odgovor skenera (`<STX><SOH>0000@GRDDUR5000<ACK>;<ETX>`, bez CR)
  stigne kasnije i ostane u `_receivePipe`. Petlja barkodova (`TryProcessBarcode`) traži CR, pa ga **spoji sa sledećim
  skenom**: kod kurira ili servisni kod ne prolazi. Za skener `EmptyReaderBeforeWrite` nije uključen, a `Read` posle isteka
  roka briše samo ulazni bafer porta, ne i ono što je već u pipe-u.
- `CheckPresence` poziva `AcceptBarcodes` i u `try` i u `finally` (drugi poziv ne radi ništa, ali je suvišan).

### Predlog

1. `EnterCommandModeAsync`: otkaže petlju i **sačeka** njen kraj (`WaitAsync`, rok 2 s; petlja je otkaziva, pa izlazi
   odmah). Ako ne izađe u roku: upozorenje u logu i provera vraća `false` bez pisanja na port (umesto izuzetka u
   `PipeReader`-u). `Dispose` čeka sinhrono sa istim rokom. `EnterCommandMode` ostaje kao omotač zbog postojećih poziva
   (`SerialDevicesContractTests`).
2. Zaostali odgovor ne sme da uđe u barkod: `TryProcessBarcode` odbacuje okvir odgovora skenera (počinje sa `<STX><SOH>`,
   završava se sa `<ETX>`) pre traženja CR, uz Debug zapis. To pokriva i odgovor koji stigne posle povratka u prijem
   barkodova, što pražnjenje pre povratka ne može da pokrije.
3. Pre slanja komande isprazniti ono što je ostalo u pipe-u (`EmptyReaderBeforeWrite` samo u komandnom režimu, ili isto
   pražnjenje u `SendReceive`), da odgovor na prethodnu otkazanu proveru ne bude pročitan kao odgovor na novu.
4. Ukloniti dupli `AcceptBarcodes` iz `try` u `CheckPresence` (ostaje u `finally`).

Pre izmene proveriti da li je barkod koji počinje sa STX moguć (format skenera i podešavanja prefiksa); ako jeste, okvir
se prepoznaje po celom obliku `<STX><SOH>…@GRD…<ETX>`, ne samo po prvom bajtu.

### Testovi

- `TopPos.Simulators.Tests` (Linux, simulator skenera preko pty-ja, kao `Scanner_answers_presence_check_and_sends_barcode`):
  - provera prisustva dok skener prima barkodove, ponovljena više puta zaredom → svaki put `true`, posle nje barkod stiže;
  - provera otkazana odmah posle slanja (simulator sa kašnjenjem odgovora, ili test koji piše odgovor u pty kasnije),
    pa sken → stiže tačno barkod, bez ostatka odgovora.
- Jedinični test za `TryProcessBarcode`: okvir odgovora + `PKT00001\r` u istom baferu → barkod `PKT00001`.
- Simulator skenera nema kašnjenje odgovora; simulatori se preuzimaju iz v2 (`tools/sync-v2-simulators.sh`), pa test sa
  kasnim odgovorom koristi sopstveni pty (kao `SerialClientTests`), ne izmenu simulatora.

## 2. POS terminal: beskonačno ponavljanje zahteva (`EcrConnectorV3.process`)

### Činjenice iz koda

- U petlji slanja (`EcrConnectorV3.process`) brojač pokušaja raste **samo na istek čekanja ACK-a** (`timeout`). Ako stigne
  bajt koji nije ACK (NAK, smeće zbog pogrešne brzine, drugi uređaj na portu), petlja odmah šalje poruku ponovo, bez
  ograničenja (`continue` dok `num != 3`, a `num` se ne menja).
- `PosClient.DoTransaction` zove `EcrPort.DoTransactionV3` sinhrono, bez spoljnog roka. Otkazivanje zove
  `EcrPort.CancelTransaction`, koje samo postavlja `CancelTransactionFlag`; petlja slanja ga ne proverava (proverava
  `CancelTransactionPerformed`, koji se postavlja tek u fazi poruka). Kiosk ostaje zauzet (zaključavanje transakcije), a
  prozor statusa posle 10 s prikaže „Nije povezan“ dok petlja i dalje radi.
- ECR drži port u statičkom polju `EcrConnectorV3.comPort` (`CommunicationPortV3 : SerialPort`). Kad se port zatvori spolja:
  `readChar` baci izuzetak na `BytesToRead` → `success = false`, `timeout = false` → `process` vrati `COM_UNAVAILABLE`;
  `writeMessage` takođe uhvati izuzetak i vrati isti ishod. Sledeća transakcija otvara nov port (`new CommunicationPortV3()`),
  pa zatvaranje ne ostavlja trajnu štetu. Ovo treba potvrditi testom, ne samo čitanjem koda.
- Usput: `readChar` čeka ACK u petlji bez pauze (zauzme jezgro do `WaitForAckTimeout`); to je ECR i ne menja se.

### Predlog

U `PosClient`, oko `DoTransactionV3` (i ponovljenog poziva posle `FunctionTimeout`), nadzor faze pre prihvatanja zahteva:

1. Dok terminal nije prihvatio zahtev (nije stigla nijedna poruka terminala preko postojećih handlera:
   `MessageReceived`, `ExtendedMessageReceived`, `FunctionMessageReceived`), nadzor sme da prekine transakciju:
   - kad stigne otkazivanje (`cancellationToken`) i `DoTransactionV3` ne izađe u kratkom roku (npr. 2 s), ili
   - kad faza slanja traje duže od roka izvedenog iz konfiguracije (npr. 4 × `WaitForAckTimeout` + 5 s; normalno ECR posle
     3 isteka sam odustane).
   Prekid = zatvaranje `EcrConnectorV3.comPort` preko reflection-a (kao `readResult`), uz upozorenje u logu. Kiosk dobija
   `ComUnavailable` i radi kao kad terminal nije povezan.
2. Posle prve poruke terminala nadzor se isključuje: terminal je prihvatio zahtev i možda je u toku naplata, pa se port
   ne zatvara spolja (otkazivanje i istek u toj fazi rešava ECR, kao do sada). Tako nadzor ne može da prekine plaćanje.
3. Ako reflection ne nađe polje (druga verzija ECR-a): upozorenje pri pokretanju, kao za `readResult`, i ponašanje kao sada.

Pre izmene: proveriti da li ECR šalje poruke terminala i pre ACK-a (tada je uslov „prihvatio“ pogrešan) i da li
zatvaranje porta iz druge niti dok `readChar` čita može da baci izuzetak van `try` bloka ECR-a (u tom slučaju `DoTransactionV3`
ga hvata i vraća 7 = `PosError`, što je i dalje prihvatljivo, ali se mora videti u testu).

### Testovi

- Jedinični test na Linuxu sa pty parom (kao `SerialClientTests`): test je „terminal“ i na svaki zahtev ECR-a odgovori NAK.
  - bez otkazivanja: `DoTransaction` se završi u roku nadzora sa `ComUnavailable`;
  - sa otkazivanjem posle 1 s: završi se za najviše 2 s + margina;
  - posle toga nova transakcija na istom portu sa ispravnim odgovorima prolazi (port nije ostao zauzet).
- Test da nadzor ne prekida transakciju posle prve poruke terminala: „terminal“ pošalje ACK i poruku čekanja, pa ćuti duže
  od roka nadzora → ishod daje ECR (`FunctionTimeout`), ne nadzor.
- Simulator POS-a nema kvar „NAK na svaki zahtev“ (ima `NoResponse`, `WrongAckByte`, `FreezeAfterAck`…). Ako treba E2E,
  kvar se dodaje u v2 simulator i preuzima sinhronizacijom; za ispravku je dovoljan pty test.

## Koraci (posle odluke korisnika)

- [ ] Skener: `EnterCommandModeAsync` sa čekanjem petlje, odbacivanje okvira odgovora u `TryProcessBarcode`, pražnjenje pre
      komande, dupli `AcceptBarcodes`; testovi gore
- [ ] POS: nadzor faze slanja u `PosClient` (otkazivanje i rok), zatvaranje `EcrConnectorV3.comPort` preko reflection-a,
      isključen posle prve poruke terminala; pty testovi gore
- [ ] Pun E2E na .63 (POS i skener scenariji)
- [ ] Za v2 isto, u paketu ispravki za v2
