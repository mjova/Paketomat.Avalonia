# Plan otpornosti dnevnika na kvar diska (22.12.2026)

**Status: urađeno 27.12.2026** (v4; v2 u paketu ispravki). Nastalo 22.12.2026 iz Codex pregleda pomoći kuriru (`782ed63..2a6ef89`). Korisnik se složio da se ovo
ne radi uz pomoć kuriru, nego kao poseban zadatak. Svi slučajevi su ista tema: šta Agent vidi kad upis u dnevnik
operacija (`AgentOperationJournal`) ne uspe ili zastane, pa proces padne ili se restartuje. Važi za servisnu sesiju i
pomoć kuriru (i za v2, gde je kod isti).

## Slučajevi

1. **Odbijen početak posle restarta izgleda kao počeo.** Početni zapis sesije (`InProgress`) je na disku, a upis kraja
   (`Busy`, odnosno `InternalError`) ne uspe jer se disk u međuvremenu popunio. Posle restarta `RecoverSessionRecord`
   zaključi taj zapis kao `Completed`/`ProcessRestart`, pa ponovljen `Begin*` i `GetCommandResult` javljaju da je sesija
   počela, iako ju je workflow odbio i Agent je dobio `Busy`/`InternalError`.
   Predlog: zapis razlikuje „čeka prijem workflow-a“ od „prihvaćena“ (npr. polje ili poseban `Message` pri početnom upisu,
   prepis posle `_host.StartAsync == true`); oporavak nepotvrđenog početka vraća `OutcomeUnknown`, ne `Completed`.
   Test: restart uz onemogućenu zamenu fajla i očuvan početni zapis (ne brisanje celog direktorijuma).
   Isti nalaz je 22.12.2026 dao i Codex pregled v2 posle prenosa pomoći kuriru i DoorStates (nalaz 3).
2. **Istek roka prijave pre prijema workflow-a.** Rok prijave (`AuthDeadline`) teče od stvaranja sesije, a tajmer radi i
   dok host još čeka ulazak u workflow. Ako početni upis zastane duže od roka (120 s), `AuthTimeout` može da završi sesiju
   sa `Completed` pre nego što host odbije početak; `AbortStartAsync` tada preuzme već završen kraj, a original dobija
   `Busy`, dok dnevnik trajno čuva `Completed`.
   Predlog: rok prijave (i tajmer) počinje tek kad workflow prihvati sesiju, ili istek i odbijanje idu kroz zajedničko stanje
   početka. Test: kontrolisano vreme, host zadržan, istek, pa odbijanje; odgovor i sačuvan zapis moraju se slagati.
3. **`OpenDoors` bez zapisa posle pada.** Ako upis zapisa otvaranja u dnevnik ne uspe, a namera u zapisu sesije uspe i proces
   padne pre završnog upisa, `GetCommandResult` za `RequestId` otvaranja vraća `ResultNotFound` (otvaranje se vidi samo u
   rezultatu sesije). Poznato od prvog Codex pregleda 22.12.2026.
   Predlog: oporavak sesije pravi i zapis otvaranja iz namere u zapisu sesije (`OutcomeUnknown`), ili `GetCommandResult`
   za nepoznat `RequestId` traži namere u zapisima sesija.

4. **Objava upisa koji nije stigao na disk.** `SaveAndPublishAsync` ne gleda ishod `SaveSessionAsync`: redni broj i
   `Changed` se objavljuju i kad upis ne uspe, a Agent čita sesiju iz memorije. U praćenju vrata (DoorStates, `c6b31f8`)
   zatvorena vrata odmah izlaze iz praćenja, pa ako su to bila poslednja, ništa više ne ponavlja upis. Posle pada Agent ima
   potvrđeno `Closed`, a oporavljen dnevnik `Open`, ta vrata u `DoorsNotClosed` i nove redne brojeve koji se mogu poklopiti
   sa već viđenim. Smer greške je bezbedan (vrata se vode kao možda otvorena), ali Agent i dnevnik se ne slažu. Isto važi za
   ostale upise koji idu kroz `SaveAndPublishAsync` (prijava, otvaranje).
   Predlog: objavljivati tek posle uspešnog upisa, a neuspeo upis ponavljati (npr. skener ponavlja upis dok ne uspe, a kraj
   sesije čeka uspešan upis). Nalaz Codex pregleda v2, 22.12.2026 (nalaz 2).

## Koraci (posle odluke korisnika)

- [x] Slučaj 1: oznaka prijema u zapisu sesije, oporavak nepotvrđenog početka → `OutcomeUnknown`, test sa očuvanim početnim zapisom
- [x] Slučaj 2: rok prijave od prijema workflow-a, test sa kontrolisanim vremenom
- [x] Slučaj 3: zapis otvaranja iz namere pri oporavku, test pada između upisa namere i zapisa otvaranja
- [x] Slučaj 4: objava tek posle uspešnog upisa i ponavljanje neuspelog, test sa upisom koji ne uspe pa uspe
- [x] Ugovor: proveriti da li Agent razlikuje `OutcomeUnknown` za `Begin*` (pitanje za ServiceAgent) — dogovoreno 27.12.2026, `RemoteService.md`
- [ ] Za v2 isto, u paketu ispravki za v2
