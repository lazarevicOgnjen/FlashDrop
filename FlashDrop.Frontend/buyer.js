let kupacIme = "";
let izabraniVaucer = null;
let kupacAkcije = [];
let kupacVauceri = [];
let kupacUcitavanje = 0;
let zapamceniVauceri = [];

function pokreniPanelKupca(username) {
    kupacIme = username;

    const veza = new EventSource("/api/stream");
    veza.onopen = osveziKupca;
    veza.onmessage = osveziKupca;

    window.addEventListener("storage", osveziKupca);

    osveziKupca();
    setInterval(otkucajKupca, 1000);
}

function kljucVaucera() {
    return "flashdrop-vauceri-" + kupacIme;
}

function procitajIdjeve() {
    try {
        const sacuvano = JSON.parse(localStorage.getItem(kljucVaucera()));
        if (Array.isArray(sacuvano)) {
            return sacuvano;
        }
    } catch {
    }
    return zapamceniVauceri;
}

function upisiIdjeve(idjevi) {
    zapamceniVauceri = idjevi;
    try {
        localStorage.setItem(kljucVaucera(), JSON.stringify(idjevi));
    } catch {
    }
}

async function ucitajVaucer(id) {
    const odgovor = await fetch("/api/orders/" + id);
    if (odgovor.status === 404) {
        return null;
    }
    if (!odgovor.ok) {
        throw new Error("vaučeri trenutno nisu dostupni.");
    }

    const vaucer = await odgovor.json();
    const akcija = await fetch("/api/sales/" + vaucer.saleId);
    if (akcija.ok) {
        const podaci = await akcija.json();
        vaucer.naziv = podaci.naziv;
        vaucer.adresa = podaci.radnjaAdresa;
    }
    return vaucer;
}

async function osveziKupca() {
    const redniBroj = ++kupacUcitavanje;

    try {
        const idjevi = procitajIdjeve();

        // ne zavise jedno od drugog, pa sve saljemo odjednom
        const [noveAkcije, rangLista, ucitani] = await Promise.all([
            pozoviApi("/sales", "GET"),
            pozoviApi("/sales/trending", "GET"),
            Promise.all(idjevi.map(ucitajVaucer))
        ]);

        if (redniBroj !== kupacUcitavanje) {
            return;
        }

        const obrisani = idjevi.filter((id, i) => ucitani[i] === null);
        if (obrisani.length > 0) {
            upisiIdjeve(procitajIdjeve().filter(id => !obrisani.includes(id)));
        }

        kupacAkcije = noveAkcije;
        kupacVauceri = ucitani.filter(vaucer => vaucer !== null).reverse();

        prikaziPonudu();
        prikaziRangListu("rangListaKupca", rangLista);
        prikaziVaucere();
    } catch (greska) {
        prikaziPoruku("Podaci nisu učitani: " + greska.message, "greska");
    }
}

function prikaziPrazno(tabela, tekst, kolona) {
    const red = dodajElement(tabela, "tr", "", "");
    dodajElement(red, "td", tekst, "").colSpan = kolona;
}

function prikaziPonudu() {
    const tabela = nadji("ponuda");
    tabela.replaceChildren();

    if (kupacAkcije.length === 0) {
        prikaziPrazno(tabela, "Trenutno nema aktivnih akcija.", 5);
        return;
    }

    for (const akcija of kupacAkcije) {
        const red = dodajElement(tabela, "tr", "", "");

        const celijaArtikal = dodajElement(red, "td", "", "");
        dodajElement(celijaArtikal, "div", akcija.naziv, "naziv");
        dodajElement(celijaArtikal, "div", akcija.opis, "sitno");
        dodajElement(celijaArtikal, "div", akcija.radnjaAdresa, "sitno");

        const celijaCena = dodajElement(red, "td", "", "");
        const etiketa = dodajElement(celijaCena, "div", "", "etiketa");
        dodajElement(etiketa, "s", formatirajCenu(akcija.staraCena), "");
        dodajElement(etiketa, "strong", formatirajCenu(akcija.akcijskaCena), "");

        dodajElement(red, "td", "Na stanju: " + akcija.dostupnaKolicina, "");

        const celijaVreme = dodajElement(red, "td", "", "vreme");
        celijaVreme.id = "ponuda-vreme-" + akcija.id;
        prikaziVreme(celijaVreme, akcija.ttlSeconds);

        const celijaDugme = dodajElement(red, "td", "", "dugmici");
        const rasprodato = akcija.dostupnaKolicina === 0;
        dodajDugme(celijaDugme, rasprodato ? "Rasprodato" : "Rezerviši", "", event => rezervisi(akcija, event.currentTarget));
        celijaDugme.firstChild.disabled = rasprodato || akcija.ttlSeconds === 0;
    }
}

function prikaziVaucere() {
    const tabela = nadji("mojiVauceri");
    tabela.replaceChildren();

    if (kupacVauceri.length === 0) {
        prikaziPrazno(tabela, "Još nemaš nijedan vaučer.", 4);
        return;
    }

    for (const vaucer of kupacVauceri) {
        const red = dodajElement(tabela, "tr", "", "");

        const celijaVaucer = dodajElement(red, "td", "", "");
        dodajElement(celijaVaucer, "div", vaucer.naziv || "Artikal", "naziv");
        dodajElement(celijaVaucer, "div", vaucer.adresa || "", "sitno");
        dodajElement(celijaVaucer, "div", "Kod: " + vaucer.vaucerKod, "sitno");
        dodajElement(celijaVaucer, "div", "ID rezervacije: " + vaucer.id, "sitno");

        dodajElement(red, "td", nazivStatusa(vaucer.status), "");

        const celijaVreme = dodajElement(red, "td", "", "vreme");
        const celijaDugme = dodajElement(red, "td", "", "dugmici");

        if (vaucer.status === "CEKA_PREUZIMANJE") {
            celijaVreme.id = "vaucer-vreme-" + vaucer.id;
            prikaziVreme(celijaVreme, vaucer.ttlSeconds);
            dodajDugme(celijaDugme, "Odustani", "obrisi", () => otvoriOdustajanje(vaucer));
        }
    }
}

function otkucajKupca() {
    let istekloNesto = false;

    for (const [stavke, prefiks] of [[kupacAkcije, "ponuda-vreme-"], [kupacVauceri, "vaucer-vreme-"]]) {
        for (const stavka of stavke) {
            if (stavka.ttlSeconds > 0) {
                stavka.ttlSeconds--;
                istekloNesto = istekloNesto || stavka.ttlSeconds === 0;
            }

            const celija = nadji(prefiks + stavka.id);
            if (celija) {
                prikaziVreme(celija, stavka.ttlSeconds);
            }
        }
    }

    if (istekloNesto) {
        osveziKupca();
    }
}

async function rezervisi(akcija, dugme) {
    const rok = Number(nadji("rokPreuzimanja").value);
    dugme.disabled = true;

    try {
        const vaucer = await pozoviApi("/sales/" + akcija.id + "/reserve", "POST",
            { kupacIme: kupacIme, izabraniRokMin: rok });
        upisiIdjeve([...procitajIdjeve(), vaucer.id]);
        prikaziPoruku("Rezervisano. Kod vaučera: " + vaucer.vaucerKod, "uspeh");
    } catch (greska) {
        prikaziPoruku(greska.message, "greska");
        dugme.disabled = false;
    }

    await osveziKupca();
}

function otvoriOdustajanje(vaucer) {
    izabraniVaucer = vaucer;
    nadji("nazivOdustajanje").textContent = vaucer.naziv || "Artikal";
    nadji("prozorOdustajanje").showModal();
}

async function odustani(event) {
    event.preventDefault();
    nadji("prozorOdustajanje").close();

    try {
        await pozoviApi("/orders/" + izabraniVaucer.id, "DELETE");
        prikaziPoruku("Rezervacija je otkazana.", "uspeh");
    } catch (greska) {
        prikaziPoruku(greska.message, "greska");
    }

    await osveziKupca();
}

nadji("formaOdustajanje").addEventListener("submit", odustani);
nadji("zatvoriOdustajanje").addEventListener("click", () => nadji("prozorOdustajanje").close());
