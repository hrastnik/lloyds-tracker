# Lloyds Tracker — Linux

Nativni Linux tray port macOS menu bar aplikacije za praćenje vremena, u Lloyds Digital
vizualnom stilu (crna `#070707` + žuta `#FBDE07`). Ista funkcionalnost, isti JSON format
podataka kao macOS i Windows verzija.

Sjedi u traci i u zadanom intervalu (default 15 min) pita **"Na čemu radiš?"**. Odgovor
**nije obavezan** — prompt se može preskočiti, pa taj period čeka u sljedećem promptu.
Odgovori se spremaju lokalno kao JSON, a na kraju dana dobiješ grupirani pregled koji možeš
kopirati ili exportati u CSV.

## Tehnologija

- **Rust + GTK4** (`gtk4-rs`) — nativni toolkit na GNOME-u i dostupan svugdje; binary se
  dinamički linka na sistemski GTK, pa ostaje mali (release build je reda veličine 1–2 MB;
  točna veličina je u CI artifactu).
- **Traka: `ksni`** (čisti Rust, preko `zbus`) — GTK4 **nema** podršku za tray ikonu, pa
  ikona ide preko [StatusNotifierItem](https://www.freedesktop.org/wiki/Specifications/StatusNotifierItem/)
  spec-a (KDE/freedesktop). Meni crta desktop (host), a ne aplikacija.
- **DBus (`zbus`)** za detekciju neaktivnosti i zaključanog ekrana.
- **Izgled ne ovisi o temi sustava.** Svi prozori su Lloyds crni, a i nativni widgeti
  (padajući izbornici i njihovi popoveri, brojčana polja, prekidači, tabovi u postavkama)
  stilizirani su u `theme.rs`, pa izgledaju isto na svijetloj i tamnoj GTK temi. App uz to
  traži tamnu varijantu teme (`gtk-application-prefer-dark-theme`) za ono što CSS ne
  pokriva (npr. GTK-ov dijalog za spremanje CSV-a, kad nema portala).
- **HTTP: `ureq` + rustls** samo za provjeru nove verzije (GitHub API); TLS je čisti Rust,
  pa nema ovisnosti o sistemskom OpenSSL-u.

### Preduvjeti za pokretanje

| Što | Zašto | Instalacija |
|---|---|---|
| GTK 4.10+ (`libgtk-4-1`) | UI | dolazi s GNOME/KDE distribucijama |
| StatusNotifierItem host | ikona u traci | KDE Plasma ima ugrađeno; **GNOME treba** [AppIndicator ekstenziju](https://extensions.gnome.org/extension/615/appindicator-support/) |
| `canberra-gtk-play` (ili `paplay` / `pw-play` / `aplay`) | zvuk kod prompta | opcionalno — bez njega je prompt tih |

Bez SNI hosta aplikacija i dalje radi (promptovi, podsjetnici, auto-stop), samo nema ikone
u traci — pa se pregled i postavke otvaraju ponovnim pokretanjem `lloyds-tracker`.

## Build i instalacija

Za build treba Rust toolchain (stable) i GTK4 dev paket:

```sh
sudo apt install libgtk-4-dev build-essential     # Debian/Ubuntu
sudo dnf install gtk4-devel                       # Fedora
sudo pacman -S gtk4                               # Arch
```

```sh
cd linux
./build.sh                    # → linux/dist/lloyds-tracker-linux-x86_64.tar.gz
cd dist && tar -xzf lloyds-tracker-linux-x86_64.tar.gz
./lloyds-tracker-linux-x86_64/install.sh
```

`install.sh` instalira u home (bez roota): binary u `~/.local/bin`, `.desktop` u
`~/.local/share/applications`, ikonu u `~/.local/share/icons`. Deinstalacija:
`install.sh --uninstall` (podaci ostaju).

Za razvoj: `cargo run` iz `linux/` foldera.

## Korištenje

Isto kao macOS i Windows verzija:

1. **Klik** na ikonu u traci → meni → **Start — počni radni dan**.
2. Svakih 15 min iskoči prompt, pre-fillan zadnjim unosom:
   - `Enter` — spremi
   - `↑` / `↓` — listanje povijesti
   - `Esc` / *Preskoči* — ne bilježi ništa, period se vraća u sljedeći prompt
   - `✂` na traci blokova — razbij period na više unosa
   - *Odgodi 5 min* — snooze (samo floating stil)
3. **Zapiši sada** — ručni prompt kad god treba (npr. kod prebacivanja na drugi projekt).
4. **Pauziraj** (15/30/60 min ili do nastavka) — vrijeme se bilježi kao pauza.
5. **Završi dan** → pregled dana (grupirano/kronološki), *Kopiraj pregled*, *Kopiraj AI prompt* ili *Export CSV*.

Pop-upi se pojavljuju **s fade-inom**, a tipkovnicu preuzimaju ~0.9 s nakon toga — prompt koji
iskoči dok pišeš u drugoj aplikaciji tako ne presretne ostatak rečenice (ni ne pregazi
pre-fill). Do tada prozor tipke **odbacuje** (v. [Što je namjerno drukčije](#što-je-namjerno-drukčije)).

Meni u traci prikazuje status, sljedeći prompt (**vrijeme**, npr. `Sljedeći prompt u 10:15`,
a ne živo odbrojavanje kao macOS popover — meni crta host preko DBus-a, pa bi sekundno
osvježavanje bilo promet bez koristi), ukupno vrijeme i zadnjih 8 unosa.

### Preskakanje prompta

Odgovor nije obavezan. *Preskoči* (ili `Esc`) ne bilježi ništa i **period se ne troši** — sam
iskoči u sljedećem promptu, produžen za novi interval: preskočiš 10:00–10:15, a u 10:30 te
prompt pita za 10:00–10:30 (i to se može razbiti na više unosa s `✂`). Isto vrijedi i za
pojedini blok razbijenog perioda — ostavi ga praznog i vratit će se.

Ako između preskočenog perioda i sljedećeg stane pauza (period nije više susjedan), preskočeno
se nosi kao **zasebni red** iznad crte (`↩ 09:45–10:15`) — popuni ga kad znaš ili ostavi dalje.
Zadnji prompt dana nosi i te redove; ono što se tamo preskoči više se ne bilježi.

### Ručni prompt — "Zapiši sada"

U meniju u traci, dok je tracking aktivan. Zapisuje period **od zadnjeg zapisa do sada**, bez
čekanja na interval — za trenutak kad usred projekta A uskoči hitan zadatak na projektu B.

Uz opis perioda ima i polje **„Nastavljam s”** (nije obavezno): taj tekst se ne bilježi kao
unos, nego postaje **pre-fill sljedećeg prompta** — pa te redovni prompt u zakazano vrijeme
pita za ostatak intervala već s opisom projekta B. Ritam promptanja se ne mijenja: sljedeći
prompt iskoči u svoje vrijeme (10:15, 10:30…) kao i inače.

### Pregled dana

Otvara se na **današnjem danu** i prati ga (prozor ostavljen otvoren preko ponoći sam prijeđe
na novi dan). Strelice ‹ › idu po danima, a na prošlom danu pojavi se gumb **Danas**. Prošli
dan na koji si sam otišao ostaje i kad zatvoriš prozor ili prijeđeš u drugi — ali ako se
prozoru ne vratiš **10 minuta**, iduće otvaranje iz trake vrati pregled na danas. Kraj dana
ga otvara na upravo zatvorenom danu.

Klik na bilo koji red u tabu **Kronološki** otvara **uređivač na mjestu reda**: vrijeme
*od*/*do* upisuje se rukom (`9:30`, `930`, `9`…; strelice ↑/↓ pomiču za 5 min), uz opis (s
izborom iz povijesti) i vrstu (rad/pauza). Trajanje se računa uživo, Enter sprema, Esc
odustaje, a **Obriši** je u istom uređivaču. Radi i za prijašnje dane (takav unos ne ide u
povijest, pa ne mijenja pre-fill sljedećeg prompta). Kod spojenog reda
(`2×`) promjena samo opisa ili vrste zadržava blokove, a promjena vremena ih **stopi u jedan
unos** — novi raspon nema stare granice blokova (uređivač na to i upozori).
Vrijeme koje nisi dirao ostaje točno kakvo je bilo (sa sekundama), pa ispravak samo opisa ne
pomiče unos. Kraj upisan prije početka znači **sutradan** (`23:30`–`00:30`, `…`–`00:00`), do
12 h trajanja — `10:00`–`9:00` je i dalje greška.

**Dodavanje unosa:** nezabilježeno vrijeme između unosa (≥ 1 min) prikazuje se kao
isprekidani red `+ 10:15–10:45 nezabilježeno · 30m` — klik ga popuni novim unosom. Gumb
**+ Dodaj unos** na dnu (i u praznom danu) predlaže raspon od kraja zadnjeg unosa (ili
početka radnog dana) u trajanju jednog intervala. Ako se novi ili ispravljeni unos preklapa
s drugima, **on ima prednost**: preklopljeni dio ostalih unosa se odreže (ili ih razdvoji
ili makne) — uređivač prije spremanja javi s koliko se unosa preklapa.
Unos smije sezati i u budućnost — sate koje znaš unaprijed možeš upisati odmah, a prompt to
vrijeme ne pita kad sat do njega dođe (danas prijedlog ide najkasnije do sada, osim ako
zadnji unos već završava kasnije — tad se nastavlja na njega). Ručni unos ima
prednost i pred promptom: vrijeme koje si danas već upisao rukom sljedeći prompt više ne pita,
a ako je prompt bio otvoren od prije, odgovor (kao i pauza ili odsutnost) popuni samo ono što
je ostalo nepokriveno — ništa se ne broji dvaput.

U tabu **Kronološki** opcija **Spoji susjedne unose istog naziva** (uključena po defaultu)
prikazuje niz susjednih unosa istog opisa kao jedan — `Mamic web 14:45–15:00` +
`Mamic web 15:00–15:15` postaje `Mamic web 14:45–15:15`, s oznakom koliko je blokova
spojeno (`2×`). Spajaju se samo neposredni susjedi (jedan završava kad drugi počinje), pa
pauza ili drugi opis između prekida niz. Brisanje spojenog reda briše sve njegove blokove.
Postavka se pamti.

### Početak radnog dana

Podsjetnik da se pokrene tracking javlja se na dva načina:

- **Kod pokretanja aplikacije** — pop-up čim se app digne (npr. nakon paljenja računala).
  Upaljeno prije početka radnog dana (npr. u 8:00 uz početak u 8:30) šuti i javi se tek u
  zadano vrijeme.
- **U zadano vrijeme početka radnog dana** (default **8:30**) — isti pop-up iskoči u to
  vrijeme, a ako je računalo tada spavalo, čim ga probudiš. Javlja se jednom dnevno, a
  pokretanje dana iz menija ga preskače.

Ispod Starta su dva načina da se pop-up makne bez pokretanja dana:

- **Podsjeti za 1 h** — odgoda; strelice ‹ › mijenjaju trajanje u koracima od 30 min, najviše
  do kraja radnog dana (bez auto-stopa do ponoći). Pop-up se ponovno prikazuje u to vrijeme
  ili, ako se u međuvremenu zaključa ekran ili računalo zaspi (zaklopljen laptop), čim se
  korisnik vrati za računalo — što dođe prije. Spavanje se prepoznaje po rupi od barem
  minute između tickova, a zaključan ekran preko DBusa (vidi *Odsutnost*). Esc (i zatvaranje prozora) znači isto.
  Odgoda se pamti samo dok aplikacija radi, a ukida je Start, novi dan ili isključivanje oba podsjetnika. Kad do kraja
  radnog dana ne stane ni 30 min, odgoda se ne nudi i Esc samo zatvara pop-up.
- **Ne prikazuj danas** — do kraja dana ne iskače nijedan od ta dva podsjetnika, ni nakon
  restarta aplikacije (`startReminderMutedDay` u `settings.json`). Uz link piše kad se
  podsjetnik sljedeći put javlja (*sljedeći put sutra u 08:30*, u petak uz preskakanje
  vikenda *u ponedjeljak*). Dok je dan utišan, meni u traci nad Startom nudi *Vrati današnji
  podsjetnik*, koji vraća podsjetnike bez da pop-up odmah iskoči. Start iz
  menija također poništava utišan dan.

**Vikendom** (subota i nedjelja) se ne javlja nijedan od njih — opcija *Preskoči vikende*,
default uključena. Tracking se i vikendom može pokrenuti ručno iz menija.

**Nakon kraja radnog dana** — vremena *Automatskog zaustavljanja* (default 16:00) — također se
ne javlja nijedan: računalo upaljeno ili laptop probuđen navečer ne pita za početak dana. Bez
uključenog auto-stopa kraj radnog dana nije zadan, pa tog ograničenja nema.

Uz uključenu **nadoknadu** (default) pop-up, kad je radni dan već počeo, nudi *Start od
8:30*, a strelice ‹ › uz gumb pomiču početak za jedan interval (uz 15 min u 9:42: 8:30,
8:45 … 9:15, 9:30). Zadnji korak je početak trenutnog intervala — isto što i start od sada.
Dok pop-up stoji otvoren, ponuda prati sat (u 11:05 zadnji korak je 11:00), a već odabrano
vrijeme ostaje odabrano.
Nakon Starta prompt **odmah** pita za propušteno vrijeme — od odabranog početka do početka
tekućeg intervala (start od 8:30 u 9:42 → 8:30–9:30); tekući interval ide u sljedeći,
redovni prompt. To razdoblje možeš razbiti na više unosa (`✂`).
Postojeći unosi se ne diraju: ako je jutro već djelomično zabilježeno, ponuda počinje od
kraja zadnjeg današnjeg unosa. Nadoknada se uvijek odnosi na **današnji** dan.

### Odsutnost

Dvije neovisne opcije, **obje po defaultu isključene**:

- **Detekcija neaktivnosti (tipkovnica/miš)** — nema inputa dulje od praga (default 5 min).
- **Bilježi pauzu kad je ekran zaključan**.

Kad je opcija uključena, prompt se odgađa dok se ne vratiš; po povratku te pita što si radio
prije odsutnosti, a samo razdoblje odsutnosti se bilježi kao pauza. Isto vrijedi i kad odeš
od već otvorenog prompta: ako sljedeća granica intervala zatekne odsutnost, prompt se ne
produžuje nego zatvori, a po povratku te pita samo za vrijeme do odsutnosti. Pauza se
zapisuje čim se vratiš i traje do povratka — vrijeme dok odgovaraš je već novi period. Ako
povratni prompt umjesto odgovora zatvoriš sa *Završi dan* ili *Pauziraj*, odsutnost ostaje
zapisana, a rad prije nje se pita kao zaseban red. Ako računalo zaspi odmah nakon
zaključavanja (zatvoren poklopac), odsutnost počinje kad je zaspalo, a ne tek kad se
probudi. Ako su obje isključene, prompt te u zakazano vrijeme samo pita što si radio.

Oboje ovisi o desktopu, jer Wayland namjerno nema globalni input hook. Redom se traži prvi
dostupan servis, a **što je stvarno pronađeno piše u postavkama** (tab *Radni dan*):

| | GNOME | KDE Plasma | fallback |
|---|---|---|---|
| Neaktivnost | `org.gnome.Mutter.IdleMonitor` | `org.freedesktop.ScreenSaver.GetSessionIdleTime` | nema (opcija nema efekta) |
| Zaključan ekran | `org.gnome.ScreenSaver` | `org.freedesktop.ScreenSaver` | `logind` `LockedHint` |

### Automatsko zaustavljanje

Da tracking ne ostane pokrenut preko noći, dan se **sam zatvara u zadano vrijeme**
(default **16:00**, mijenja se u postavkama).

Minutu prije iskoči upozorenje — s odbrojavanjem i trakom koja se prazni — i nudi produženje
**+15 / +30 / +45 / +1 h** (na svakom gumbu piše do kada), plus *Zaustavi sad*. Produženje
vrijedi **samo za taj dan**; postavka ostaje nepromijenjena.

Zaustavljanje u toj zadnjoj minuti bilježi zadnji period **do zakazanog vremena** — dan
uvijek završi na 16:00, a ne na 15:59. Ako se ne reagira, dan se zatvara sam: zadnji period
završava u zakazano vrijeme, pa unosi ostaju ispravni i kad se odgovori sljedeći dan.
Dok zadnji prompt čeka odgovor, meni u traci umjesto *Pauziraj* / *Završi dan* nudi samo
*Otvori zadnji zapis* (status: „Kraj dana — čeka zadnji zapis").

#### Prompt koji je prenoćio

Zatvoriš laptop bez odgovora na prompt i otvoriš ga **sutra**: dan se ne nastavlja od jučer.
Čim se app probudi, period se **odreže na zadano vrijeme zaustavljanja** i dan se zatvara, pa
zadnji prompt pita za taj skraćeni period (i to piše u njemu) — a odgovor završi kod jučerašnjeg
datuma, s ispravnim vremenima. Produženja iz upozorenja (+15 / +30 / +45 / +1 h) se poštuju:
rez je na produženom vremenu. Pregled dana se nakon tog odgovora otvori na jučerašnjem danu
(kraj dana uvijek otvara pregled na dan koji je upravo zatvoren, i kad je prozor već otvoren).

Dok tracking ne radi, „danas" prati sat: nakon ponoći meni u traci pokazuje današnje unose i
prije Starta. Sesija koja još traje (i zadnji prompt koji čeka odgovor) drži svoj dan do kraja.

Ograda vrijedi i kad je automatsko zaustavljanje **isključeno** — tada se koristi vrijeme iz
te sekcije, a ako je rad zabilježen i preko njega (npr. rad poslije ponoći), dan se zatvara u
ponoć.

Dan pokrenut tek **nakon** vremena zaustavljanja (start u 20:00 uz auto-stop u 16:00 →
zaustavljanje je zakazano za sutra) smije prijeći ponoć dok računalo radi. Ako je računalo
**spavalo** preko granice dana (≥ 30 min bez ticka, npr. poklopac zatvoren navečer), dan se
zatvara u trenutku kad je zaspalo, a zadnji prompt pita samo za period do tada.

#### Računalo ugašeno usred dana

Tracking u tijeku pamti se u `session.json`, pa gašenje ili restart računala (i gašenje
aplikacije) ne izgubi dan:

- **Upališ ga isti dan, još u radnom vremenu** — tracking se sam nastavlja (bez pop-upa) i
  prompt odmah pita što si radio od zadnjeg zapisa do početka tekućeg intervala.
- **Upališ ga nakon kraja radnog dana (ili sutra)** — dan se zatvara u zadano vrijeme
  zaustavljanja (uz eventualno produženje), a zadnji prompt pita za blokove od zadnjeg
  zapisa do tada — isto kao kad je laptop tada bio zatvoren.
- Zadnji prompt kraja dana koji je čekao odgovor pita se ponovno.

Pauza i odsutnost se ne pamte — nakon gašenja se nastavlja kao rad.

### Nova verzija

Jednom dnevno (prvi put ~15 s nakon pokretanja) aplikacija pita GitHub za zadnji release
(`api.github.com/repos/hrastnik/lloyds-tracker/releases/latest`). Ako je objavljena novija
verzija od pokrenute, javi se **jednom po verziji** pop-upom (*Ažuriraj* / *Kasnije*), a na vrhu
menija u traci ostaje stavka `Nova verzija X · Ažuriraj`. Pop-up ne iskače preko prompta,
podsjetnika ni upozorenja (čeka da se maknu) ni na zaključan ekran. Ako provjera ne uspije
(nema mreže), ponavlja se za sat. Isključuje se u *Postavke → Sustav → Provjeravaj nove
verzije*; tamo je i trenutna verzija, gumb *Provjeri sada* i, dok je novija verzija poznata,
*Ažuriraj na X*.

**Ažuriraj** (`update.rs`, `Updater`) na pomoćnom threadu preuzme
`lloyds-tracker-linux-x86_64.tar.gz` iz releasea, provjeri veličinu i SHA-256 (GitHub
`digest`, `ring`), raspakira ga (`tar`) u privremeni folder pokraj binaryja i novi
`lloyds-tracker` preimenuje preko pokrenutog (Linux to dopušta i dok radi). Ikona i `.desktop`
ostaju, pa `install.sh` ne treba. Zatim se app ugasi, a mala `sh` skripta pričeka da izađe i
pokrene novu verziju — tek tad, jer GTK aplikacija je jedinstvena i ranije pokretanje bi samo
probudilo staru. Nova verzija dobije `LLOYDS_TRACKER_AFTER_UPDATE=1` (GTK odbija nepoznate
argumente), nastavi tracking i u promptu za propušteno kaže „Aplikacija je ažurirana”. Folder
s binaryjem mora biti zapisiv (`~/.local/bin` iz `install.sh` jest); ako nešto ne uspije,
pop-up, meni i postavke pokažu razlog, a isti gumb (*Preuzmi ručno*) otvara release
stranicu. Bez klika se ništa ne instalira.

## Postavke

Traka → *Postavke…* — četiri taba: **Promptanje**, **Radni dan**, **Sustav**, **AI prompt**.

| Postavka | Default |
|---|---|
| Interval promptanja | 15 min (5–60) |
| Stil prompta | Floating panel / Cijeli ekran (preko svega) |
| Zvuk kod prompta | uključen |
| Podsjetnik na početak radnog dana + vrijeme | uključeno, 8:30 |
| Ponudi i nadoknadu od tog vremena | uključeno |
| Preskoči vikende (bez podsjetnika subotom i nedjeljom) | uključeno |
| Automatsko zaustavljanje + vrijeme | uključeno, 16:00 |
| Detekcija neaktivnosti (tipkovnica/miš) + prag | isključena, 5 min |
| Bilježi pauzu kad je ekran zaključan | isključeno |
| Broj zapamćenih unosa (povijest) | 15 |
| Pokreni kod prijave (autostart) | isključeno |
| Podsjetnik kod pokretanja (pop-up) | uključeno |
| Provjeravaj nove verzije (GitHub, jednom dnevno) | uključeno |
| Spoji susjedne unose istog naziva (toggle u *Pregled dana → Kronološki*) | uključeno |
| Lokacija logova | zadani folder (vidi [Podaci](#podaci)) |
| AI prompt (za *Kopiraj AI prompt* u pregledu dana) | zadani prompt |

**AI prompt** (zadnji tab) je tekst koji gumb *Kopiraj AI prompt* u pregledu dana kopira u
clipboard — za AI agenta (npr. Claude Code) koji iz njega upiše dan u Productive. Zadani prompt
je općenit za sve u Lloyds Digitalu: pristup Productiveu, postupak (provjeri što je već
upisano, prije upisa pitaj sve nejasno, na kraju poruka za PM-a), pravila upisa i PM-ovi. Na
dno (*Moje napomene*) svatko dopiše svoj tim, projekte i stalna mapiranja. Oznake se kod
kopiranja zamijene podacima prikazanog dana: `{dan}` (ponedjeljak), `{datum}` (14.12.2026.) i
`{datoteka}` (putanja do JSON-a tog dana — agent unose čita iz njega). U `settings.json` je pod
`aiPrompt`; prazno znači zadani prompt, pa *Vrati zadani prompt* samo obriše vlastiti tekst.

**Lokacija logova** (tab *Sustav*) je folder u koji se upisuju dnevne datoteke
(`2026-07-15.json`), izravno u njega. *Promijeni…* odabere novi folder i premjesti postojeće
logove; ako u novom folderu za neki dan već postoji log, unosi se spoje (ništa se ne prebriše),
a datoteka koja nije ispravan log ostaje gdje je. *Vrati zadanu* ih na isti način vrati.
`settings.json`, `history.json` i `session.json` su uvijek u zadanom folderu. Ako odabrani
folder nije dostupan (odspojen disk, obrisan, nema prava pisanja), logovi privremeno idu u
zadani, postavke to jave, a čim se folder vrati (provjera svakih 30 s) presele se u njega. U
`settings.json` je pod `logFolder`; prazno znači zadani folder. Isti folder (npr. sinkroniziran)
nemoj koristiti na više računala koja trackaju istovremeno — zadnji zapis dana prebriše tuđi.

**Pokreni kod prijave** piše/briše `~/.config/autostart/lloyds-tracker.desktop` (XDG
autostart, poštuju ga GNOME i KDE). `Exec` pokazuje na trenutno pokrenuti binary, pa radi i
kad app nije instalirana u `~/.local/bin`. Kod pokretanja se stanje uskladi s postavkom —
ako je `settings.json` prenesen s drugog računala ili je binary premješten (`Exec` pokazuje
na stari file), `.desktop` se sam (pre)napiše. Ako je autostart isključen u postavkama
desktopa (KDE `Hidden=true`, GNOME Tweaks `X-GNOME-Autostart-enabled=false`), app to ne
dira nego javi u postavkama; isključi/uključi opciju da ga vratiš.

## Podaci

Sve je lokalno, u istom čitljivom JSON formatu kao macOS i Windows verzija:

```
~/.local/share/LloydsTracker/          # ili $XDG_DATA_HOME/LloydsTracker
├── 2026-07-15.json   # unosi po danu (start, end, text, kind)
├── history.json      # povijest unosa za pre-fill
├── session.json      # tracking u tijeku (nastavak nakon gašenja računala)
└── settings.json     # postavke
```

Vremena su ISO 8601 (UTC, npr. `2026-07-15T07:45:00Z`), a ključevi u datotekama idu
abecedno — kao što ih piše macOS `sortedKeys` encoder — pa su datoteke izravno
kompatibilne. CSV export: `start,end,minutes,text,kind`, vremena isto u UTC-u.

Dnevne datoteke mogu biti i u drugom folderu — *Postavke → Sustav → Lokacija logova*.

Datoteka koja se ne da pročitati (krnja, ručno pokvarena) se ne prebriše: app je preimenuje
u npr. `2026-07-15.json.corrupt-20260715-143000` i nastavi kao da je nema (prazan dan /
default postavke), pa se original može ručno popraviti i vratiti.

## Struktura koda

```
linux/src/
├── main.rs             # App: engine + prozori + traka, 1s tick, red efekata
├── engine.rs           # stanje, prompt logika, idle/pauze, auto-stop, Effect
├── tray.rs             # ksni Tray: meni, snapshot, naredbe prema aplikaciji
├── icon.rs             # cairo brand pločica: ikone u traci po stanju
├── prompt.rs           # floating panel / fullscreen prompt + traka blokova
├── summary.rs          # pregled dana, copy/CSV export, ispravak/dodavanje/brisanje
├── entry_edit.rs       # uređivač unosa na mjestu reda (Pregled dana → Kronološki)
├── settings_window.rs  # postavke (3 taba)
├── startup_reminder.rs # pop-up podsjetnik (pokretanje + početak radnog dana)
├── auto_stop.rs        # upozorenje 1 min prije auto-stopa + produženja
├── update.rs           # provjera nove verzije i Ažuriraj (GitHub API, ureq + rustls)
├── update_popup.rs     # pop-up "Nova verzija" (jednom po verziji)
├── idle.rs             # DBus: Mutter IdleMonitor / ScreenSaver
├── session.rs          # DBus: zaključan ekran (GNOME / freedesktop / logind)
├── autostart.rs        # XDG autostart .desktop
├── sound.rs            # canberra-gtk-play / paplay / pw-play / aplay
├── store.rs            # JSON pohrana (atomski zapis)
├── models.rs           # Entry, AppSettings, PromptRequest, grupiranje
├── ui.rs               # graditelji widgeta (label, button, hbox…) + PanelFade
└── theme.rs            # Lloyds boje, hr formatiranje, CSS
```

## Mapiranje macOS → Linux

| macOS (SwiftUI/AppKit) | Linux (Rust/GTK4) |
|---|---|
| `MenuBarExtra` + popover | `ksni` StatusNotifierItem + DBus meni (`tray.rs`) |
| `NSPanel` (floating) / borderless `NSWindow` (fullscreen) | `gtk::Window` (`decorated(false)`) / `fullscreen()` |
| `ObservableObject` + `@Published` | `Rc<RefCell<TrackerEngine>>` + red `Effect`-a |
| `CGEventSource.secondsSinceLastEventType` | `org.gnome.Mutter.IdleMonitor` / `org.freedesktop.ScreenSaver` |
| `com.apple.screenIsLocked` notifikacije | `ScreenSaver.GetActive` / logind `LockedHint` (polling u ticku) |
| `SMAppService` (launch at login) | `~/.config/autostart/*.desktop` |
| `~/Library/Application Support/LloydsTracker` | `~/.local/share/LloydsTracker` |
| SF Symbols (clock/pause/moon) | cairo-crtane ikone (`icon.rs`) |
| `NSSound("Glass")` | `canberra-gtk-play -i message` (+ fallbackovi) |
| `NSPasteboard` | `gtk::Widget::clipboard()` |
| `NSSavePanel` | `gtk::FileDialog` |
| `NSOpenPanel` (lokacija logova) | `gtk::FileDialog::select_folder` |
| `PanelFade` (`NSAnimationContext` + odgođeni `makeKey`) | `ui::PanelFade` (`set_opacity` u `glib::timeout` + odgođeno hvatanje tipki) |
| `EntryEditor` (uređivač u listi, `@State draft`) | `EntryEditor` (`GtkBox`); sadržaj se ne slaže iznova dok je otvoren ni kad se podaci nisu promijenili (tick svake sekunde) |
| SwiftUI `DatePicker(.hourAndMinute)` | dva `SpinButton`-a (sat + minuta) |
| `.help(…)` tooltip | `set_tooltip_text` |
| `UpdateChecker.swift` (`URLSession`) | `update.rs` (`ureq` na pomoćnom threadu, rezultat kanalom na GTK thread) |
| `Updater.swift` (`ditto`, `codesign`, `sh` zamjena `.app`-a) | `update.rs` → `Updater` (`tar`, `rename` preko binaryja, `sh` ga pokrene nakon izlaza) |
| `UpdatePopup.swift` | `update_popup.rs` |
| `NSWorkspace.open(url)` | `gio::AppInfo::launch_default_for_uri` |

### Što je namjerno drukčije

- **Pozicija prozora.** GTK4 nema API za pozicioniranje prozora ni za "always on top"
  (Wayland to prepušta compositoru), pa floating prompt ne sjeda u gornji desni kut nego
  ga smješta window manager. **Fullscreen stil radi identično na sva tri porta** i zato je
  preporučen na Linuxu.
- **Meni u traci** je host-renderiran (DBus), pa nema živog odbrojavanja ni brand stila —
  prikazuje vrijeme sljedećeg prompta i zadnjih 8 unosa kao neaktivne stavke.
- **Odgoda tipkovnice.** Da pop-up ne presretne rečenicu koju pišeš u drugoj aplikaciji,
  macOS prozor tek nakon ~0.9 s postane *key* — do tada tipke normalno idu prethodnoj
  aplikaciji. GTK4 nema pandan `makeKey`-u i ne može vratiti fokus onome od koga ga je
  compositor uzeo, pa Linux port tipke u tom međuvremenu **odbacuje** (hvata ih u capture
  fazi) i tek onda fokusira polje. Efekt je isti tamo gdje je važan — ništa ne završi u
  promptu — ali te tipke su izgubljene, a ne isporučene prethodnoj aplikaciji.
- **Povratak fokusa.** macOS i Windows nakon zatvaranja pop-upa izričito vrate fokus
  aplikaciji u kojoj si radio (`FocusReturn`). GTK4 ne može aktivirati tuđi prozor (Wayland
  to ne dopušta), pa Linux port nema pandan — fokus nakon zatvaranja vraća window manager /
  compositor, što GNOME i KDE rade sami.
- **Cmd+Tab pandan** ne postoji: aplikacija je tray-only i prozori se pojave u pregledu
  prozora samo dok su otvoreni.
