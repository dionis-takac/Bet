# OddsWatcher

.NET 10 aplikacija koja pred početak meča poredi **Mozzart** kvote sa **Pinnacle** kvotama i šalje **Telegram** poruku kad Mozzart plaća više nego što ishod vredi.
Kvote uzima sa PulseScore API-ja (Pinnacle preko **PS3838**, koji ima iste kvote) i čuva ih u SQL Server bazi. Prate se sve lige koje imaju obe kladionice:

- **fudbal**: 1 / X / 2 i golovi 0-2 / 3+
- **košarka**: samo pobednik sa produžecima (poene i hendikep Mozzart računa bez produžetaka, a Pinnacle sa njima, pa nisu uporedivi)
- **tenis**: pobednik meča. Vremena početka su često okvirna, a pravila za predaju meča mogu da se razlikuju između kladionica.
- **hokej**: konačan ishod 1 / X / 2 za 60 minuta, bez produžetaka i penala (Mozzart nema pobednika sa produžecima). Preuzima se najčešće na 10 minuta.

## Pokretanje

1. **API ključevi** (ne stavljaj ih u appsettings.json):
   ```powershell
   cd src\OddsWatcher
   dotnet user-secrets set "PulseScore:ApiKey" "PULSESCORE_KLJUC"
   dotnet user-secrets set "Telegram:BotToken" "123456:ABC..."   # od @BotFather
   ```
2. **Baza**: podrazumevano je `.\SQLEXPRESS`, baza `OddsWatcher`. Tabele se prave same pri prvom pokretanju.
   Connection string se menja u `appsettings.json` → `ConnectionStrings:Db`.
3. `dotnet run`, pa otvori http://localhost:5052
4. **Podešavanja**: pošalji botu `/start`, klikni „Pronađi chat ID“, upiši ga i klikni „Sačuvaj“, pa „Pošalji test poruku“.

Kao Windows servis (radi 24/7):
```powershell
dotnet publish src\OddsWatcher -c Release -o C:\OddsWatcher
sc.exe create OddsWatcher binPath= "C:\OddsWatcher\OddsWatcher.exe" start= auto
```
Za servis ključeve stavi u environment varijable (`PulseScore__ApiKey`, `Telegram__BotToken`) jer user-secrets radi samo u Development režimu.
Nalog servisa mora imati pristup SQL bazi.

Na Linux serveru, preko Dockera: [deploy/README.md](deploy/README.md).

## Alarm

1. Fer kvota = Pinnacle kvota × zbir (1 / kvota) za sve ishode, tj. kvota bez marže.
2. Mozzart kvota mora da bude bar X% iznad fer (podrazumevano 5%), a Pinnacle kvota najviše 8.00.
3. Do početka je najviše N sati (podrazumevano 1) i najmanje 5 minuta.
4. Ako je podešeno trajanje, uslov mora toliko da potraje. Posle restarta čekanje kreće ispočetka.

Poruka stiže najviše jednom po meču, za ishod koji je najviše iznad fer kvote, i sadrži najmanju kvotu po kojoj se igra. Ista granica se vidi i na stranici „Pregled“.

## Kvote i potrošnja poziva

- 1 poziv = jedna kladionica, jedan sport i 30 mečeva iz svih liga, poređanih po početku. Uzima se onoliko strana koliko treba da se pokrije period alarma, a najviše 2 za fudbal (60 mečeva) i 1 za košarku i hokej (30): prednost imaju mečevi koji pre počinju, ostali dolaze na red kasnije. Kvote se proveravaju i alarm šalje posle svake strane, bez čekanja ostalih strana i sportova.
- Svaki sport ima svoj raspored i može da se isključi u Podešavanjima.
- Poziva se na svaki ciklus (podrazumevano 5 min), ali samo dok neki zajednički meč počinje u tom periodu; inače miruje do sledećeg, najviše 3 h. Noću nema poziva.
- Isti meč se prepoznaje po vremenu (do 20 min razlike, tenis do 3 h) i imenima timova. Par sa jako različitim kvotama se odbacuje.
- Koriste se samo kvote iz poslednjeg preuzimanja: meč koji nestane sa spiska ili ima zaključanu kvotu ne daje alarm.
- Pozivi se broje po mesecu. Kad se limit potroši ili servis ne radi, **alarmi ne stižu**, a na „Pregledu“ stoji upozorenje.
- Brzina je ograničena po kladionici (besplatno 1/s, Starter 1/min); aplikacija sama čeka po zaglavljima odgovora.

## Statistika

Stranica „Statistika“ pokazuje da li bi se igra isplatila, bez pravog novca. Svaki ishod se beleži jednom, po istom pravilu kao alarm.
Posebna kartica „Rano“ prati drugo pravilo, bez alarma: podrazumevano bar 10% iznad fer, od 3 h do 1 h pre meča. Kvote za to se uzimaju na oko 15 min i troše dodatne pozive, u okviru istog ograničenja strana; isključuje se u Podešavanjima.
Konačni rezultati se uzimaju sa LiveScore-a (`ResultsService`), besplatno i bez ključa: jedan zahtev po sportu i danu, od 1 h i 50 min posle početka, pa na 15 min dok meč ne završi. Ne troše PulseScore pozive.
Za fudbal važi rezultat posle 90 minuta, za hokej posle 60 minuta, a za košarku sa produžecima. Meč koji se ne nađe ni posle 24 h se poništava.
Ta adresa nije zvanično dokumentovana: ako prestane da radi, opklade ostaju na čekanju, a alarmi rade i dalje.
Dok je meč u toku, opklada na čekanju u Statistici pokazuje rezultat uživo (npr. „uživo 2:1 · 74'“), sa iste adrese na svaki minut (`LiveScoresWorker`): jedan zahtev po sportu, i samo dok postoji takva opklada. Strana ga osvežava sama. Čim LiveScore javi da je meč završen, ishod se odmah upisuje (i noću). Za mečeve koje LiveScore ne prati uživo (slabije lige, stoni tenis) rezultat uživo i konačan ishod dolaze sa bet365 preko PulseScore-a (`Bet365LiveWorker`): na 10 min se po sportu čita lista mečeva uživo (30 po pozivu), pa jedan poziv pokriva sve tvoje mečeve tog sporta sa te strane (dugme „Osveži rezultate uživo“ u Statistici odmah), a na kraju jednom njegov rezultat. Košarka i stoni tenis se tada obračunavaju sami, hokej ako ima sve tri trećine, a fudbal osim kupova i plej-ofa (rezultat može da uključi produžetke). Troši PulseScore pozive (oko 6–18 na sat po sportu sa takvim mečem, a ne po meču; plus 1–3 po sportu na dugme) i preskače se kad potrošnja ide iznad proseka za taj deo meseca.
Ishod bez rezultata meča (upisan ručno ili poništen jer meč nije nađen) automatski se zamenjuje čim rezultat stigne, do 7 dana posle meča. U svakoj listi je najviše jedna opklada po meču.

## MaxBet i Starbet

Kvote ove dve kladionice se uzimaju sa API-ja koje koriste i njihovi sajtovi, na 5 min, bez ključa i bez PulseScore poziva. Zajednički deo je `OddsFeed` i `OddsFeedWorker`, a čitanje sajta je u `MaxBetService` i `StarbetService`. Svaka kladionica ima svoj worker, pa greška ili blokada jedne ne utiče na drugu ni na Mozzart.
Na „Mečevima“ stoje pored Mozzart kvota, a najveća je obojena. **Alarm i statistika su samo za Mozzart**; MaxBet i Starbet po istom pravilu idu samo u svoje kartice „… evidencija“ u Statistici, bez Telegram poruke.
**Stoni tenis** se poredi samo sa MaxBet-om, a osnova je bet365 (PulseScore, jedan poziv na 5 min), jer Pinnacle na PulseScore-u nema stoni tenis. Samo evidencija, bez alarma; LiveScore nema stoni tenis, pa se ishod upisuje ručno, a najbolji pokazatelj je završna kvota. Preskače se kad PulseScore potrošnja ide iznad proseka za taj deo meseca, da Mozzart alarmi ne ostanu bez poziva; isključuje se u Podešavanjima.
Porede se isti ishodi kao kod Mozzarta: 1/X/2 (hokej 60 min), pobednik košarke sa produžecima i tenisa, i 0-2 / 3+ gola. Starbet pobednika košarke nema u zbirnoj ponudi, pa ga uzima posebnim pozivom, samo za mečeve uparene sa Pinnacle-om.
Preuzimanje je **isključeno** dok se ne uključi sa `"MaxBet": { "Enabled": true }` (odnosno `"Starbet"`) u `appsettings.json`, ili `MAXBET_ENABLED=true` i `STARBET_ENABLED=true` u `.env` kod Dockera. Dok je isključeno, API se uopšte ne zove. Kad je uključeno, u noćnoj pauzi iz Podešavanja ne zove se, isto kao PulseScore; rezultati (LiveScore) rade i noću. „Proveri sada“ odmah preuzima sve (PulseScore, MaxBet, Starbet), i u noćnoj pauzi.
Oba sajta stoje iza Cloudflare-a, koji zahteve sa servera odbija, pa idu kroz tunel do kućnog računara (`deploy/README.md`, „MaxBet preko kućne veze“; isti tunel služi obema). Kad Cloudflare ipak traži proveru, preuzimanje se ne zaobilazi nego pauzira 15–60 min, a u „Tehničkim detaljima“ piše greška.

## Napomene

- Šema baze se pravi preko `EnsureCreated`, a nove kolone se dodaju u `Program.cs`. Baza iz ranije verzije ima i kolone koje se više ne koriste.
- Web interfejs nema prijavu i sluša samo na `localhost`.
