// akcije koje su trenutno u tabeli, treba nam zbog odbrojavanja
let akcije = [];

// ko je prijavljen, uz to ime backend zna cije akcije da vrati
let imeProdavca = "";

// akcija za koju je trenutno otvoren prozor
let izabranaAkcija = null;

// rezervacija koju prodavac hoce da otkaze
let izabranaRezervacija = null;

function nadji(id) {
    return document.getElementById(id);
}

function prikaziPoruku(tekst, vrsta) {
    nadji("poruka").textContent = tekst;
    nadji("poruka").className = vrsta;
}

// svi pozivi ka backendu idu ovuda, da ne pisemo isto deset puta
async function pozoviApi(putanja, metoda, podaci) {
    const opcije = { method: metoda };

    if (podaci) {
        opcije.headers = { "Content-Type": "application/json" };
        opcije.body = JSON.stringify(podaci);
    }

    const odgovor = await fetch("/api" + putanja, opcije);

    // brisanje vraca 204, tu nema sta da se cita
    if (odgovor.status === 204) {
        return null;
    }

    if (!odgovor.ok) {
        let poruka = "Zahtev nije uspeo. Proverite unete podatke i pokušajte ponovo.";
        try {
            const greska = await odgovor.json();
            poruka = greska.message;
        } catch {
            // backend nije poslao objasnjenje, ostaje nasa poruka
        }
        throw new Error(poruka);
    }

    return await odgovor.json();
}

// ---------- prijava ----------

async function prijaviSe(event) {
    // bez ovoga bi forma osvezila celu stranicu
    event.preventDefault();

    try {
        const username = nadji("username").value;
        const korisnik = await pozoviApi("/login", "POST", { username: username });

        nadji("prijava").hidden = true;
        nadji("korisnik").hidden = false;
        nadji("imeKorisnika").textContent = korisnik.username;
        prikaziPoruku("", "");

        if (korisnik.role === "prodavac") {
            nadji("panelProdavca").hidden = false;
            pokreniPanelProdavca(korisnik.username);
        } else {
            nadji("panelKupca").hidden = false;
            pokreniPanelKupca(korisnik.username);
        }
    } catch (greska) {
        prikaziPoruku(greska.message, "greska");
    }
}

function odjaviSe() {
    // nista ne pamtimo, pa je osvezavanje stranice dovoljno za odjavu
    location.reload();
}

function pokreniPanelProdavca(username) {
    imeProdavca = username;

    // otvorena veza, backend nam sam javi kad se nesto promeni
    const veza = new EventSource("/api/stream");

    // kad se veza otvori ili vrati posle prekida, uzmi sveze podatke
    veza.onopen = osveziSve;
    veza.onmessage = osveziSve;

    osveziSve();
    setInterval(odbrojavaj, 1000);
}

// ---------- ucitavanje i prikaz ----------

async function osveziSve() {
    try {
        // ne zavise jedno od drugog, pa sva tri saljemo odjednom
        const [mojeAkcije, statistika, rangLista] = await Promise.all([
            pozoviApi("/sales?prodavac=" + imeProdavca, "GET"),
            pozoviApi("/stats?prodavac=" + imeProdavca, "GET"),
            pozoviApi("/sales/trending", "GET")
        ]);

        akcije = mojeAkcije;
        prikaziAkcije();
        prikaziStatistiku(statistika);
        prikaziRangListu("rangLista", rangLista);
        await osveziRezervacije();
    } catch (greska) {
        prikaziPoruku("Podaci nisu učitani: " + greska.message, "greska");
    }
}

// pravi jedan element sa tekstom i ubacuje ga gde treba
function dodajElement(roditelj, oznaka, tekst, klasa) {
    const element = document.createElement(oznaka);
    // textContent a ne innerHTML, da niko ne podmetne kod kroz naziv akcije
    element.textContent = tekst;
    element.className = klasa;
    roditelj.appendChild(element);
    return element;
}

function dodajDugme(celija, tekst, klasa, akcijaNaKlik) {
    const dugme = dodajElement(celija, "button", tekst, klasa);
    dugme.type = "button";
    dugme.addEventListener("click", akcijaNaKlik);
}

// 10000 postaje 10.000 RSD
function formatirajCenu(cena) {
    return cena.toLocaleString("sr-Latn-RS") + " RSD";
}

function dodajBrojku(lista, naziv, vrednost) {
    const stavka = dodajElement(lista, "li", "", "");
    dodajElement(stavka, "strong", vrednost, "");
    dodajElement(stavka, "span", naziv, "");
}

function prikaziAkcije() {
    const tabela = nadji("listaAkcija");
    // isprazni staru tabelu pa je napuni ispocetka
    tabela.replaceChildren();

    if (akcije.length === 0) {
        const red = dodajElement(tabela, "tr", "", "");
        const celija = dodajElement(red, "td", "Trenutno nema aktivnih akcija. Objavi prvu kroz formu Nova akcija.", "");
        celija.colSpan = 5;
        return;
    }

    for (const akcija of akcije) {
        const red = dodajElement(tabela, "tr", "", "");

        const celijaArtikal = dodajElement(red, "td", "", "");
        dodajElement(celijaArtikal, "div", akcija.naziv, "naziv");
        dodajElement(celijaArtikal, "div", akcija.opis, "sitno");
        dodajElement(celijaArtikal, "div", akcija.radnjaAdresa, "sitno");

        // zuta etiketa, stara cena precrtana a nova velika
        const celijaCena = dodajElement(red, "td", "", "");
        const etiketa = dodajElement(celijaCena, "div", "", "etiketa");
        dodajElement(etiketa, "s", formatirajCenu(akcija.staraCena), "");
        dodajElement(etiketa, "strong", formatirajCenu(akcija.akcijskaCena), "");

        // crtica pokazuje koliko je jos ostalo na stanju
        const zaliha = akcija.dostupnaKolicina + " od " + akcija.pocetnaKolicina;
        const celijaZaliha = dodajElement(red, "td", zaliha, "");
        const crtica = dodajElement(celijaZaliha, "progress", "", "");
        crtica.max = akcija.pocetnaKolicina;
        crtica.value = akcija.dostupnaKolicina;
        crtica.ariaLabel = "Preostala zaliha";

        const celijaVreme = dodajElement(red, "td", "", "vreme");
        celijaVreme.id = "vreme-" + akcija.id;
        prikaziVreme(celijaVreme, akcija.ttlSeconds);

        const celijaDugmici = dodajElement(red, "td", "", "dugmici");
        dodajDugme(celijaDugmici, "Produži", "produzi", () => otvoriProduzenje(akcija));
        dodajDugme(celijaDugmici, "Zaliha", "", () => otvoriZalihu(akcija));
        dodajDugme(celijaDugmici, "Obriši", "obrisi", () => otvoriBrisanje(akcija));
    }
}

function prikaziStatistiku(statistika) {
    const lista = nadji("statistika");
    lista.replaceChildren();

    dodajBrojku(lista, "Aktivne akcije", statistika.aktivneAkcije);
    dodajBrojku(lista, "Završene akcije", statistika.zavrseneAkcije);
    dodajBrojku(lista, "Ukupno rezervacija", statistika.ukupnoRezervacija);
    dodajBrojku(lista, "Čeka preuzimanje", statistika.cekaPreuzimanje);
    dodajBrojku(lista, "Preuzeto vaučera", statistika.preuzetoVaucera);
    dodajBrojku(lista, "Isteklo vaučera", statistika.istekloVaucera);
    dodajBrojku(lista, "Preostalo artikala", statistika.preostaloArtikala);
    dodajBrojku(lista, "Realizacija", statistika.procenatRealizacije + "%");
}

// istu listu vide i prodavac i kupac, samo je na drugom mestu na stranici
function prikaziRangListu(idListe, rangLista) {
    const lista = nadji(idListe);
    lista.replaceChildren();

    if (rangLista.length === 0) {
        lista.textContent = "Još nema preuzimanja.";
        return;
    }

    // prva akcija ima najvise preuzimanja, njena etiketa je najduza
    const najvise = rangLista[0].score;

    for (const stavka of rangLista) {
        const red = dodajElement(lista, "li", "", "");
        dodajElement(red, "span", stavka.naziv, "naziv");

        // ostale etikete su krace, srazmerno broju preuzimanja
        const etiketa = dodajElement(red, "span", stavka.score, "preuzeto");
        etiketa.style.width = (stavka.score / najvise * 100) + "%";
    }
}

// ---------- odbrojavanje ----------

function formatirajVreme(ukupnoSekundi) {
    const sati = Math.floor(ukupnoSekundi / 3600);
    const minuti = Math.floor((ukupnoSekundi % 3600) / 60);
    const sekunde = ukupnoSekundi % 60;
    return sati + "h " + minuti + "m " + sekunde + "s";
}

function prikaziVreme(celija, sekunde) {
    celija.textContent = formatirajVreme(sekunde);

    // ispod 5 minuta pocrveni
    if (sekunde < 300) {
        celija.className = "vreme uskoro";
    } else {
        celija.className = "vreme";
    }
}

function odbrojavaj() {
    // skidamo po sekundu ovde, da ne pitamo server svake sekunde
    odbrojavajRezervacije();

    for (const akcija of akcije) {
        if (akcija.ttlSeconds > 0) {
            akcija.ttlSeconds--;
        }

        const celija = nadji("vreme-" + akcija.id);
        if (celija) {
            prikaziVreme(celija, akcija.ttlSeconds);
        }
    }
}

// ---------- dugmici i forma ----------

async function napraviAkciju(event) {
    event.preventDefault();

    const novaAkcija = {
        naziv: nadji("naziv").value,
        opis: nadji("opis").value,
        staraCena: Number(nadji("staraCena").value),
        akcijskaCena: Number(nadji("akcijskaCena").value),
        pocetnaKolicina: Number(nadji("kolicina").value),
        radnjaAdresa: nadji("adresa").value,
        trajanjeMin: Number(nadji("trajanje").value),
        prodavac: imeProdavca
    };

    try {
        await pozoviApi("/sales", "POST", novaAkcija);
        nadji("formaAkcija").reset();
        prikaziPoruku("Akcija je objavljena.", "uspeh");
        await osveziSve();
    } catch (greska) {
        prikaziPoruku(greska.message, "greska");
    }
}

// samo otvara prozor, produzava se tek kad klikne Produzi u njemu
function otvoriProduzenje(akcija) {
    izabranaAkcija = akcija;
    nadji("nazivProduzenje").textContent = akcija.naziv;
    nadji("minutiProduzenja").value = 30;
    nadji("prozorProduzenje").showModal();
}

async function produziAkciju(event) {
    event.preventDefault();
    nadji("prozorProduzenje").close();

    const minuti = Number(nadji("minutiProduzenja").value);

    try {
        await pozoviApi("/sales/" + izabranaAkcija.id + "/extend?prodavac=" + imeProdavca, "PATCH", { minuti: minuti });
        prikaziPoruku("Akcija je produžena.", "uspeh");
        await osveziSve();
    } catch (greska) {
        prikaziPoruku(greska.message, "greska");
    }
}

function otvoriZalihu(akcija) {
    izabranaAkcija = akcija;
    nadji("nazivZaliha").textContent = akcija.naziv;
    nadji("trenutnaZaliha").textContent = akcija.dostupnaKolicina;
    nadji("brojKomada").value = 1;
    nadji("prozorZaliha").showModal();
}

async function promeniZalihu(event) {
    event.preventDefault();
    nadji("prozorZaliha").close();

    let promena = Number(nadji("brojKomada").value);

    // ista forma ima dva dugmeta, gledamo koje je kliknuto
    if (event.submitter === nadji("skiniKomade")) {
        promena = -promena;
    }

    try {
        await pozoviApi("/sales/" + izabranaAkcija.id + "/stock?prodavac=" + imeProdavca, "PATCH", { promena: promena });
        prikaziPoruku("Zaliha je promenjena.", "uspeh");
    } catch (greska) {
        prikaziPoruku(greska.message, "greska");
    }

    // osvezi i kad ne uspe, mozda je kupac bas tad rezervisao
    await osveziSve();
}

function otvoriBrisanje(akcija) {
    izabranaAkcija = akcija;
    nadji("nazivBrisanje").textContent = akcija.naziv;
    nadji("prozorBrisanje").showModal();
}

async function obrisiAkciju(event) {
    event.preventDefault();
    nadji("prozorBrisanje").close();

    try {
        await pozoviApi("/sales/" + izabranaAkcija.id + "?prodavac=" + imeProdavca, "DELETE");
        prikaziPoruku("Akcija je obrisana.", "uspeh");
        await osveziSve();
    } catch (greska) {
        prikaziPoruku(greska.message, "greska");
    }
}

let rezervacije = [];
let ucitavanjeRezervacija = 0;

function nazivStatusa(status) {
    const nazivi = { CEKA_PREUZIMANJE: "Čeka preuzimanje", PREUZETO: "Preuzeto", ISTEKLO: "Isteklo" };
    return nazivi[status] || status;
}

async function osveziRezervacije() {
    const redniBroj = ++ucitavanjeRezervacija;
    const sve = [];

    for (const akcija of akcije) {
        try {
            const lista = await pozoviApi("/sales/" + akcija.id + "/orders", "GET");
            for (const rezervacija of lista) {
                rezervacija.naziv = akcija.naziv;
                sve.push(rezervacija);
            }
        } catch {
        }
    }

    if (redniBroj === ucitavanjeRezervacija) {
        rezervacije = sve;
        prikaziRezervacije();
    }
}

function prikaziRezervacije() {
    const tabela = nadji("listaRezervacija");
    tabela.replaceChildren();

    if (rezervacije.length === 0) {
        const red = dodajElement(tabela, "tr", "", "");
        dodajElement(red, "td", "Nema rezervacija na aktivnim akcijama.", "").colSpan = 4;
        return;
    }

    for (const rezervacija of rezervacije) {
        const red = dodajElement(tabela, "tr", "", "");

        const celija = dodajElement(red, "td", "", "");
        dodajElement(celija, "div", rezervacija.naziv + ", kupac " + rezervacija.kupacIme, "naziv");
        dodajElement(celija, "div", "ID: " + rezervacija.id, "sitno");

        dodajElement(red, "td", nazivStatusa(rezervacija.status), "");
        const celijaVreme = dodajElement(red, "td", "", "vreme");
        const celijaDugme = dodajElement(red, "td", "", "dugmici");

        if (rezervacija.status === "CEKA_PREUZIMANJE") {
            celijaVreme.id = "rezervacija-vreme-" + rezervacija.id;
            prikaziVreme(celijaVreme, rezervacija.ttlSeconds);
            dodajDugme(celijaDugme, "Potvrdi preuzimanje", "",
                event => potvrdiPreuzimanje(rezervacija.id, event.currentTarget));
            dodajDugme(celijaDugme, "Otkaži", "obrisi", () => otvoriOtkazivanje(rezervacija));
        }
    }
}

function odbrojavajRezervacije() {
    let istekloNesto = false;

    for (const rezervacija of rezervacije) {
        if (rezervacija.ttlSeconds > 0) {
            rezervacija.ttlSeconds--;
            istekloNesto = istekloNesto || rezervacija.ttlSeconds === 0;
        }

        const celija = nadji("rezervacija-vreme-" + rezervacija.id);
        if (celija) {
            prikaziVreme(celija, rezervacija.ttlSeconds);
        }
    }

    if (istekloNesto) {
        osveziSve();
    }
}

async function potvrdiPreuzimanje(id, dugme) {
    dugme.disabled = true;
    let uspelo = false;

    try {
        await pozoviApi("/orders/" + encodeURIComponent(id) + "/pickup", "PUT");
        prikaziPoruku("Preuzimanje je potvrđeno.", "uspeh");
        uspelo = true;
    } catch (greska) {
        prikaziPoruku(greska.message, "greska");
    }

    dugme.disabled = false;
    await osveziSve();
    return uspelo;
}

// samo otvara prozor, otkazuje se tek kad potvrdi u njemu
function otvoriOtkazivanje(rezervacija) {
    izabranaRezervacija = rezervacija;
    nadji("nazivOtkazivanje").textContent = rezervacija.naziv;
    nadji("kupacOtkazivanje").textContent = rezervacija.kupacIme;
    nadji("prozorOtkazivanje").showModal();
}

async function otkaziRezervaciju(event) {
    event.preventDefault();
    nadji("prozorOtkazivanje").close();

    try {
        // ista ruta koju koristi i kupac kad odustane
        await pozoviApi("/orders/" + izabranaRezervacija.id, "DELETE");
        prikaziPoruku("Rezervacija je otkazana.", "uspeh");
    } catch (greska) {
        prikaziPoruku(greska.message, "greska");
    }

    // osvezi i kad ne uspe, mozda je kupac bas tad preuzeo
    await osveziSve();
}

async function potvrdiPoIdju(event) {
    event.preventDefault();

    const polje = nadji("idRezervacije");
    if (await potvrdiPreuzimanje(polje.value.trim(), event.submitter)) {
        polje.value = "";
    }
}

nadji("formaPreuzimanje").addEventListener("submit", potvrdiPoIdju);
nadji("formaPrijava").addEventListener("submit", prijaviSe);
nadji("dugmeOdjava").addEventListener("click", odjaviSe);
nadji("formaAkcija").addEventListener("submit", napraviAkciju);
nadji("formaProduzenje").addEventListener("submit", produziAkciju);
nadji("formaZaliha").addEventListener("submit", promeniZalihu);
nadji("formaBrisanje").addEventListener("submit", obrisiAkciju);
nadji("formaOtkazivanje").addEventListener("submit", otkaziRezervaciju);

// Otkazi samo zatvori prozor, nista se ne salje
nadji("otkaziProduzenje").addEventListener("click", () => nadji("prozorProduzenje").close());
nadji("otkaziZalihu").addEventListener("click", () => nadji("prozorZaliha").close());
nadji("otkaziBrisanje").addEventListener("click", () => nadji("prozorBrisanje").close());
nadji("zatvoriOtkazivanje").addEventListener("click", () => nadji("prozorOtkazivanje").close());
