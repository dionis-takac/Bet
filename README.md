# OddsWatcher

.NET 10 aplikacija koja na svakih 5 minuta preuzima kvote sa **Pinnacle** i jedne domaće kladionice preko PropLine API-ja.
Kvote čuva u SQL Server bazi i šalje **Telegram** notifikaciju kad Pinnacle kvota padne (ili poraste) za podešeni prag (10%, 20%…).

Prati tržišta **1 / X / 2** i **golove 0-2 / 3+** (linija 2.5), samo za mečeve u narednih 24 h i samo za uključene lige.

## Pokretanje

1. **API ključevi** (ne stavljaj ih u appsettings.json):
   ```powershell
   cd src\OddsWatcher
   dotnet user-secrets set "PropLine:ApiKey" "TVOJ_PROPLINE_KLJUC"
   dotnet user-secrets set "PropLine:ApiKeys:0" "DODATNI_KLJUC"   # opciono, može ih biti više (:1, :2...)
   dotnet user-secrets set "Telegram:BotToken" "123456:ABC..."   # od @BotFather
   ```
2. **Baza**: podrazumevano je `.\SQLEXPRESS`, baza `OddsWatcher`. Tabele se prave same pri prvom pokretanju.
   Connection string se menja u `appsettings.json` → `ConnectionStrings:Db`.
3. `dotnet run`, pa otvori http://localhost:5052
4. **Podešavanja**: pošalji botu `/start`, klikni „Pronađi chat ID“, upiši ga i klikni „Sačuvaj“, pa „Pošalji test poruku“.
5. **Lige**: posle prve sinhronizacije automatski je uključeno ~50 popularnih liga (od onih koje PropLine nudi).
   Možeš da ih uključuješ i isključuješ i da im daš prioritet 1–3.

Kao Windows servis (radi 24/7):
```powershell
dotnet publish src\OddsWatcher -c Release -o C:\OddsWatcher
sc.exe create OddsWatcher binPath= "C:\OddsWatcher\OddsWatcher.exe" start= auto
```
Za servis ključeve stavi u environment varijable (`PropLine__ApiKey`, opciono `PropLine__ApiKeys__0`, `Telegram__BotToken`) jer user-secrets radi samo u Development režimu.
Nalog servisa mora imati pristup SQL bazi.

## Kako ostaje u 1.000 poziva dnevno

Limit važi po ključu. `PropLine:ApiKey` je glavni, a `PropLine:ApiKeys` su rezervni i koriste se redom, tek kad se prethodni potroši.
Tempo preuzimanja se računa po glavnom ključu; rezervni ulaze u budžet tek kad glavni nema više slobodnih poziva za kvote.
Potrošen ili odbijen ključ se preskače do reseta (00:00 UTC).

| Pravilo | Implementacija |
|---|---|
| Lista liga | `/v1/sports` jednom dnevno (1 poziv) |
| Raspored | `/v1/sports/{liga}/events` za svaku uključenu ligu na svakih 6 h (podesivo), samo za uključene lige |
| Kvote | `/v1/sports/{liga}/odds?markets=h2h,totals&bookmakers=pinnacle,<domaća>`: **1 poziv = cela liga, oba tržišta, obe kladionice** |
| Samo aktivne lige | kvote se vuku samo za lige koje u bazi imaju meč u narednih 24 h |
| Raspodela budžeta | `preostalo − rezerva za raspored do UTC ponoći − sigurnosna rezerva` se deli na preostale cikluse. Ako ne može sve u jednom ciklusu, prednost imaju lige sa mečem koji uskoro počinje, one koje su dugo čekale i one sa većim prioritetom |
| Noćna pauza | od 00 do 09 h (podesivo) nema poziva, osim ako neki meč počinje pre 12 h |
| Tačan brojač | čita `X-Daily-Remaining` i `X-Daily-Used` zaglavlja; pri potrošenom limitu više ne šalje zahteve |

Primer: sa 50 liga raspored košta ~200 poziva dnevno, a ~780 ostaje za kvote. To je oko 5 liga po ciklusu tokom dana.
Pošto se kvote vuku samo za lige koje tog dana igraju, većina aktivnih liga se osvežava na svakih 5–15 minuta.
Plan za sledeći ciklus vidi se na stranici „Pregled“.

## Logika notifikacija

- **Referenca** je prva kvota koju smo videli (otvaranje) ili kvota od pre N minuta. Bira se u podešavanjima.
- `promena % = (trenutna − referentna) / referentna × 100`. Na primer, 2.00 → 1.80 je −10%.
- Za svaki prag poruka stiže **jednom po ishodu**. Kad kvota preskoči više pragova odjednom, stiže jedna poruka za najveći.
- Poruka sadrži Pinnacle otvaranje → sada, Pinnacle „fair“ kvotu (bez marže), domaću kvotu, razliku u odnosu na Pinnacle i EV.
- Opcioni filteri: „samo ako je domaća veća od Pinnacle“, minimalni EV %, ignorisanje kvota preko 8.00.

## Mečevi koji počnu ranije

PropLine ponekad ima pogrešno vreme početka i `live: false` dok meč već traje. Meč se zato označava kao započet i prestaje da se prati kad:

- PropLine javi `live: true` ili pomeri početak u prošlost,
- pre slanja alarma (početak za manje od 3 h) `/scores` pokaže da meč traje. To je najviše 1 dodatni poziv po ligi u ciklusu.

Kad meč počne ranije, to piše u logu na stranici „Pregled“.

## Napomene

- **Domaća kladionica**: PropLine pokriva uglavnom američke i međunarodne kladionice (DraftKings, FanDuel, Unibet, Betfair…).
  Srpske kladionice (Mozzart, Meridian, MaxBet…) **nisu** u njihovoj specifikaciji. Zato je podrazumevano `unibet`, a ključ se menja u podešavanjima.
  Za pravu srpsku kladionicu treba poseban izvor kvota.
- PropLine vraća američke kvote; aplikacija ih pretvara u decimalne.
- Šema baze se pravi preko `EnsureCreated`. Ako kasnije menjaš entitete, obriši bazu ili pređi na EF migracije.
- Web interfejs nema prijavu i sluša samo na `localhost`.
