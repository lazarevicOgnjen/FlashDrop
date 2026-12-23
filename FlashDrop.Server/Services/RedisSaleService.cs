using System.Globalization;
using StackExchange.Redis;

namespace FlashDrop.Server.Services;

public sealed class RedisSaleService(IConnectionMultiplexer redis, RedisEventService events)
{
    private IDatabase Db => redis.GetDatabase();

    private static string Num(decimal d) => d.ToString(CultureInfo.InvariantCulture);
    private static decimal Dec(string s) => decimal.Parse(s, CultureInfo.InvariantCulture);

    public async Task<ServiceResult<Sale>> CreateSaleAsync(CreateSaleRequest req)
    {
        var error = Validate(req);
        if (error is not null)
            return new ServiceResult<Sale>(400, Error: error);

        // akciju moze da objavi samo prodavac koji stvarno postoji
        string prodavac = req.Prodavac.Trim().ToLowerInvariant();
        if (!await Db.KeyExistsAsync(RedisKeys.User(UserRoles.Prodavac, prodavac)))
            return new ServiceResult<Sale>(404, Error: "Prodavac ne postoji.");

        var id = Guid.NewGuid().ToString("N")[..8];

        var tx = Db.CreateTransaction();
        DodajAkciju(tx, id, req with { Prodavac = prodavac });

        if (!await tx.ExecuteAsync())
            return new ServiceResult<Sale>(500, Error: "Upis u Redis nije uspeo.");

        await events.PublishAsync(new SaleEventMessage(SaleEventTypes.SaleCreated, id));
        return new ServiceResult<Sale>(201, (await ReadSaleAsync(id))!);
    }

    // upis jedne akcije, koriste ga i obicno pravljenje i pocetni podaci
    private static void DodajAkciju(ITransaction transakcija, string idAkcije, CreateSaleRequest zahtev)
    {
        var trajanje = TimeSpan.FromMinutes(zahtev.TrajanjeMin);
        var rok = DateTimeOffset.UtcNow.Add(trajanje).ToUnixTimeMilliseconds();

        _ = transakcija.HashSetAsync(RedisKeys.SaleHash(idAkcije),
        [
            new(SaleFields.Naziv, zahtev.Naziv),
            new(SaleFields.Opis, zahtev.Opis ?? ""),
            new(SaleFields.StaraCena, Num(zahtev.StaraCena)),
            new(SaleFields.AkcijskaCena, Num(zahtev.AkcijskaCena)),
            new(SaleFields.PocetnaKolicina, zahtev.PocetnaKolicina),
            new(SaleFields.DostupnaKolicina, zahtev.PocetnaKolicina),
            new(SaleFields.RadnjaAdresa, zahtev.RadnjaAdresa),
            new(SaleFields.Prodavac, zahtev.Prodavac),
            new(SaleFields.Status, SaleStatuses.Aktivno),
            new(SaleFields.ExpiresAt, rok),
        ]);
        _ = transakcija.StringSetAsync(RedisKeys.SaleTimer(idAkcije), "1", trajanje);
        _ = transakcija.SetAddAsync(RedisKeys.ActiveSales, idAkcije);
        // i u spisak tog prodavca, da posle ne trazimo njegove akcije po celoj bazi
        _ = transakcija.SetAddAsync(RedisKeys.SellerSales(zahtev.Prodavac), idAkcije);
    }

    public async Task<ServiceResult<Sale>> ExtendSaleAsync(string idAkcije, int minuti, string prodavac)
    {
        // ne moze produzenje za 0 minuta ili za tri dana, ajde bre
        if (minuti is < 1 or > 1440)
            return new ServiceResult<Sale>(400, Error: "Produženje mora biti od 1 do 1440 minuta.");

        var kljucAkcije = RedisKeys.SaleHash(idAkcije);
        var kljucTajmera = RedisKeys.SaleTimer(idAkcije);

        // probamo do 10 puta, ako neko drugi bas tad cacka istu akciju
        for (var pokusaj = 0; pokusaj < 10; pokusaj++)
        {
            var vrednosti = await Db.HashGetAsync(kljucAkcije, new RedisValue[] { SaleFields.Status, SaleFields.ExpiresAt, SaleFields.Prodavac });
            if (vrednosti[0].IsNull)
                return new ServiceResult<Sale>(404, Error: "Akcija ne postoji.");
            if (vrednosti[2] != prodavac)
                return new ServiceResult<Sale>(403, Error: "Ovo nije tvoja akcija.");
            if (vrednosti[0] != SaleStatuses.Aktivno || !await Db.KeyExistsAsync(kljucTajmera))
                return new ServiceResult<Sale>(409, Error: "Akcija nije aktivna.");

            var stariRok = vrednosti[1];
            var noviRok = (long)stariRok + (long)TimeSpan.FromMinutes(minuti).TotalMilliseconds;

            // upisi samo ako niko nije dirao rok dok smo mi racunali
            var transakcija = Db.CreateTransaction();
            transakcija.AddCondition(Condition.HashEqual(kljucAkcije, SaleFields.Status, SaleStatuses.Aktivno));
            transakcija.AddCondition(Condition.HashEqual(kljucAkcije, SaleFields.ExpiresAt, stariRok));
            transakcija.AddCondition(Condition.KeyExists(kljucTajmera));
            _ = transakcija.HashSetAsync(kljucAkcije, SaleFields.ExpiresAt, noviRok);
            _ = transakcija.KeyExpireAsync(kljucTajmera, DateTimeOffset.FromUnixTimeMilliseconds(noviRok).UtcDateTime);

            if (await transakcija.ExecuteAsync())
            {
                // javi svima da je akcija produzena, nek se osveze
                await events.PublishAsync(new SaleEventMessage(SaleEventTypes.SaleExtended, idAkcije));
                return new ServiceResult<Sale>(200, (await ReadSaleAsync(idAkcije))!);
            }
            // nije proslo, idemo ispocetka
        }

        // 10 puta zaredom neko upada, odustajemo
        return new ServiceResult<Sale>(409, Error: "Akcija se istovremeno menja. Pokušajte ponovo.");
    }

    // promena je koliko komada dodajemo, a minus znaci da skidamo
    public async Task<ServiceResult<Sale>> ChangeStockAsync(string idAkcije, int promena, string prodavac)
    {
        if (promena is 0 or < -10000 or > 10000)
            return new ServiceResult<Sale>(400, Error: "Promena zalihe mora biti od 1 do 10000 komada, sa plusom ili minusom.");

        var kljucAkcije = RedisKeys.SaleHash(idAkcije);
        var kljucTajmera = RedisKeys.SaleTimer(idAkcije);

        // isto kao kod produzenja, probamo do 10 puta
        for (var pokusaj = 0; pokusaj < 10; pokusaj++)
        {
            var vrednosti = await Db.HashGetAsync(kljucAkcije, new RedisValue[] { SaleFields.Status, SaleFields.DostupnaKolicina, SaleFields.PocetnaKolicina, SaleFields.Prodavac });
            if (vrednosti[0].IsNull)
                return new ServiceResult<Sale>(404, Error: "Akcija ne postoji.");
            if (vrednosti[3] != prodavac)
                return new ServiceResult<Sale>(403, Error: "Ovo nije tvoja akcija.");
            if (vrednosti[0] != SaleStatuses.Aktivno || !await Db.KeyExistsAsync(kljucTajmera))
                return new ServiceResult<Sale>(409, Error: "Akcija nije aktivna.");

            var dostupno = vrednosti[1];
            var pocetno = vrednosti[2];

            // ono sto su kupci vec rezervisali ne diramo, skida se samo slobodna roba
            if ((long)dostupno + promena < 0)
                return new ServiceResult<Sale>(409, Error: $"Ne možeš da skineš toliko, slobodno je još {dostupno}.");
            if ((long)pocetno + promena < 1)
                return new ServiceResult<Sale>(409, Error: "Ne možeš da skineš sve komade. Ako ne želiš više da prodaješ, obriši akciju.");

            if ((long)pocetno + promena > 1000000)
                return new ServiceResult<Sale>(409, Error: "Akcija može da ima najviše 1000000 komada.");

            var transakcija = Db.CreateTransaction();
            transakcija.AddCondition(Condition.HashEqual(kljucAkcije, SaleFields.Status, SaleStatuses.Aktivno));
            transakcija.AddCondition(Condition.KeyExists(kljucTajmera));

            // kad skidamo, zaliha mora da bude ista kao kad smo je proverili, da ne ode ispod nule
            // kad dodajemo to nije bitno, pa nas kupci koji bas tad rezervisu ne usporavaju
            if (promena < 0)
                transakcija.AddCondition(Condition.HashEqual(kljucAkcije, SaleFields.DostupnaKolicina, dostupno));

            // redis sam sabira, pa ne pregazimo ono sto je kupac u medjuvremenu rezervisao
            // menjamo obe kolicine, da "3 od 5" posle dodavanja 5 komada bude "8 od 10"
            _ = transakcija.HashIncrementAsync(kljucAkcije, SaleFields.DostupnaKolicina, promena);
            _ = transakcija.HashIncrementAsync(kljucAkcije, SaleFields.PocetnaKolicina, promena);

            if (await transakcija.ExecuteAsync())
            {
                // javi svima, da i kupci odmah vide novu zalihu
                await events.PublishAsync(new SaleEventMessage(SaleEventTypes.SaleStockChanged, idAkcije));
                return new ServiceResult<Sale>(200, (await ReadSaleAsync(idAkcije))!);
            }
            // nije proslo, sacekamo tren da se ne sudaramo opet, pa ispocetka
            await Task.Delay(Random.Shared.Next(2, 20));
        }

        return new ServiceResult<Sale>(409, Error: "Akcija se istovremeno menja. Pokušajte ponovo.");
    }

    public async Task<ServiceResult<bool>> DeleteSaleAsync(string idAkcije, string prodavac)
    {
        var kljucAkcije = RedisKeys.SaleHash(idAkcije);

        // vlasnik se nikad ne menja, pa je dovoljno da ga proverimo jednom na pocetku
        var vlasnik = await Db.HashGetAsync(kljucAkcije, SaleFields.Prodavac);
        if (vlasnik.IsNull)
            return new ServiceResult<bool>(404, Error: "Akcija ne postoji.");
        if (vlasnik != prodavac)
            return new ServiceResult<bool>(403, Error: "Ovo nije tvoja akcija.");

        // prvo samo zalepimo nalepnicu BRISANJE, da niko vise ne moze da rezervise
        var transakcija = Db.CreateTransaction();
        // bez ovog uslova bi HSET napravio akciju duha koja nikad nije postojala
        transakcija.AddCondition(Condition.HashExists(kljucAkcije, SaleFields.Status));
        _ = transakcija.HashSetAsync(kljucAkcije, SaleFields.Status, SaleStatuses.Brisanje);
        _ = transakcija.SetRemoveAsync(RedisKeys.ActiveSales, idAkcije);
        _ = transakcija.KeyDeleteAsync(RedisKeys.SaleTimer(idAkcije));

        if (!await transakcija.ExecuteAsync())
            return new ServiceResult<bool>(404, Error: "Akcija ne postoji.");

        await ResumeDeletionAsync(idAkcije);
        return new ServiceResult<bool>(204, true);
    }

    public async Task ResumeDeletionAsync(string idAkcije)
    {
        var kljucAkcije = RedisKeys.SaleHash(idAkcije);
        var kljucRezervacija = RedisKeys.SaleOrders(idAkcije);

        // brisemo samo ono sto je stvarno oznaceno za brisanje, da ne zeznemo zivu akciju
        var polja = await Db.HashGetAsync(kljucAkcije, new RedisValue[] { SaleFields.Status, SaleFields.Prodavac });
        if (polja[0] != SaleStatuses.Brisanje)
            return;

        string prodavac = polja[1].ToString();

        // pocisti sve rezervacije i njihove tajmere
        foreach (var idRezervacije in await Db.SetMembersAsync(kljucRezervacija))
        {
            var id = idRezervacije.ToString();
            await Db.KeyDeleteAsync(new RedisKey[] { RedisKeys.OrderHash(id), RedisKeys.PickupTimer(id) });
        }

        // akcija ide zadnja, dok ona postoji znamo da posao nije gotov
        var transakcija = Db.CreateTransaction();
        transakcija.AddCondition(Condition.HashEqual(kljucAkcije, SaleFields.Status, SaleStatuses.Brisanje));
        _ = transakcija.SortedSetRemoveAsync(RedisKeys.Trending, idAkcije);
        _ = transakcija.SetRemoveAsync(RedisKeys.SellerSales(prodavac), idAkcije);
        _ = transakcija.KeyDeleteAsync(new RedisKey[] { kljucRezervacija, kljucAkcije });

        // ako je neko drugi vec zavrsio brisanje, ne javljamo dvaput
        if (await transakcija.ExecuteAsync())
            await events.PublishAsync(new SaleEventMessage(SaleEventTypes.SaleDeleted, idAkcije));
    }

    public async Task CloseExpiredSaleAsync(string idAkcije)
    {
        string kljucAkcije = RedisKeys.SaleHash(idAkcije);
        string kljucTajmera = RedisKeys.SaleTimer(idAkcije);

        var transakcija = Db.CreateTransaction();

        // zatvaramo samo ako je akcija jos aktivna i tajmer je stvarno nestao
        transakcija.AddCondition(Condition.HashEqual(kljucAkcije, SaleFields.Status, SaleStatuses.Aktivno));
        transakcija.AddCondition(Condition.KeyNotExists(kljucTajmera));

        // menjamo status i sklanjamo akciju sa liste aktivnih
        _ = transakcija.HashSetAsync(kljucAkcije, SaleFields.Status, SaleStatuses.Zavrseno);
        _ = transakcija.SetRemoveAsync(RedisKeys.ActiveSales, idAkcije);
        // i sa rang liste, da se stare akcije ne gomilaju
        _ = transakcija.SortedSetRemoveAsync(RedisKeys.Trending, idAkcije);

        bool zatvorena = await transakcija.ExecuteAsync();

        // javljamo samo ako smo je bas mi zatvorili
        if (zatvorena)
        {
            var poruka = new SaleEventMessage(SaleEventTypes.SaleExpired, idAkcije);
            await events.PublishAsync(poruka);
        }
    }

    public async Task<ServiceResult<LoginResponse>> LoginAsync(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
            return new ServiceResult<LoginResponse>(400, Error: "Korisničko ime je obavezno.");

        // " Ana " i "ana" su nam ista osoba
        string ime = username.Trim().ToLowerInvariant();

        // samo slova i brojevi, da neko ne ukuca * i uloguje se kao bilo ko
        foreach (char znak in ime)
        {
            if (!char.IsLetterOrDigit(znak))
                return new ServiceResult<LoginResponse>(400, Error: "Korisničko ime sme da sadrži samo slova i brojeve.");
        }

        // ne znamo da li je kupac ili prodavac, pa trazimo user:bilo sta:ime
        var server = redis.GetServer(redis.GetEndPoints()[0]);
        var kljucevi = server.KeysAsync(RedisKeys.Database, RedisKeys.UserPattern(ime));

        await foreach (var kljuc in kljucevi)
        {
            var uloga = await Db.HashGetAsync(kljuc, UserFields.Role);
            if (uloga.HasValue)
            {
                var odgovor = new LoginResponse(ime, uloga.ToString());
                return new ServiceResult<LoginResponse>(200, odgovor);
            }
        }

        return new ServiceResult<LoginResponse>(404, Error: "Korisnik ne postoji.");
    }

    public async Task SeedDataAsync()
    {
        var transakcija = Db.CreateTransaction();

        // ako oznaka vec postoji, podaci su ranije ubaceni i ne radimo nista
        transakcija.AddCondition(Condition.KeyNotExists(RedisKeys.Seeded));

        DodajKorisnika(transakcija, UserRoles.Kupac, "marko");
        DodajKorisnika(transakcija, UserRoles.Kupac, "petar");
        DodajKorisnika(transakcija, UserRoles.Prodavac, "ana");
        DodajKorisnika(transakcija, UserRoles.Prodavac, "jovan");

        var patike = new CreateSaleRequest("Patike", "Patike za trčanje", 10000, 5000, 5, "Obrenovićeva 10, Niš", 120, "ana");
        var slusalice = new CreateSaleRequest("Slušalice", "Bežične slušalice", 6000, 3500, 10, "Vožda Karađorđa 5, Niš", 360, "ana");
        var ranac = new CreateSaleRequest("Ranac", "Ranac za laptop", 4500, 2700, 8, "Bulevar Nemanjića 20, Niš", 1440, "ana");
        var sat = new CreateSaleRequest("Sat", "Sportski sat", 12000, 7900, 4, "Cara Dušana 15, Niš", 720, "jovan");
        var lampa = new CreateSaleRequest("Lampa", "Stona lampa", 3200, 1900, 6, "Cara Dušana 15, Niš", 1440, "jovan");

        DodajAkciju(transakcija, "demo1", patike);
        DodajAkciju(transakcija, "demo2", slusalice);
        DodajAkciju(transakcija, "demo3", ranac);
        DodajAkciju(transakcija, "demo4", sat);
        DodajAkciju(transakcija, "demo5", lampa);

        // oznaka ide zajedno sa podacima, ili se upise sve ili nista
        _ = transakcija.StringSetAsync(RedisKeys.Seeded, "1");

        await transakcija.ExecuteAsync();
    }

    private static void DodajKorisnika(ITransaction transakcija, string uloga, string ime)
    {
        _ = transakcija.HashSetAsync(RedisKeys.User(uloga, ime),
        [
            new(UserFields.Username, ime),
            new(UserFields.Role, uloga),
        ]);
    }

    public async Task<List<TrendingItem>> GetTrendingAsync()
    {
        // od najvise preuzimanja ka najmanje
        var redosled = StackExchange.Redis.Order.Descending;
        var lista = new List<TrendingItem>();
        int pocetak = 0;

        // uzimamo po 10 akcija, dok ne skupimo 10 koje su na stanju
        while (lista.Count < 10)
        {
            var grupa = await Db.SortedSetRangeByRankWithScoresAsync(RedisKeys.Trending, pocetak, pocetak + 9, redosled);

            // stigli smo do kraja rang liste, nema vise
            if (grupa.Length == 0)
                break;

            // u rang listi stoji samo id, pa ostalo uzimamo iz same akcije
            // posaljemo sva citanja odjednom pa cekamo sve odgovore
            var citanja = new List<Task<RedisValue[]>>();
            foreach (var stavka in grupa)
            {
                string keyAction = RedisKeys.SaleHash(stavka.Element.ToString());
                citanja.Add(Db.HashGetAsync(keyAction, new RedisValue[] { SaleFields.Naziv, SaleFields.DostupnaKolicina, SaleFields.Status }));
            }
            var procitaneAkcije = await Task.WhenAll(citanja);

            for (int i = 0; i < grupa.Length; i++)
            {
                var naziv = procitaneAkcije[i][0];
                var kolicina = procitaneAkcije[i][1];
                var statusAction = procitaneAkcije[i][2];

                // akcija nije aktivna ili je rasprodata, preskacemo je
                if (naziv.IsNull || statusAction != SaleStatuses.Aktivno || kolicina.IsNull || (int)kolicina <= 0)
                    continue;

                lista.Add(new TrendingItem(grupa[i].Element.ToString(), naziv.ToString(), grupa[i].Score));

                // skupili smo 10, dosta je
                if (lista.Count == 10)
                    break;
            }

            // sledeci put uzimamo narednih 10
            pocetak += 10;
        }

        return lista;
    }

    public async Task<StatsResponse> GetStatsAsync(string prodavac)
    {
        int aktivne = 0;
        int zavrsene = 0;
        int ceka = 0;
        int preuzeto = 0;
        int isteklo = 0;
        long preostalo = 0;

        // id svake njegove akcije, i aktivne i zavrsene
        var saleIds = await Db.SetMembersAsync(RedisKeys.SellerSales(prodavac));

        // posaljemo sva citanja odjednom pa cekamo sve odgovore, da ne idemo u redis za svaku akciju posebno
        var citanjaAkcija = new List<Task<RedisValue[]>>();
        foreach (var idAkcije in saleIds)
        {
            string keyAction = RedisKeys.SaleHash(idAkcije.ToString());
            citanjaAkcija.Add(Db.HashGetAsync(keyAction, new RedisValue[] { SaleFields.Status, SaleFields.DostupnaKolicina }));
        }
        var procitaneAkcije = await Task.WhenAll(citanjaAkcija);

        var citanjaRezervacija = new List<Task<RedisValue[]>>();
        for (int i = 0; i < saleIds.Length; i++)
        {
            var statusAction = procitaneAkcije[i][0];

            if (statusAction == SaleStatuses.Aktivno)
            {
                aktivne++;

                // roba koju jos niko nije rezervisao
                preostalo += (long)procitaneAkcije[i][1];
            }
            else if (statusAction == SaleStatuses.Zavrseno)
            {
                zavrsene++;
            }
            else
            {
                // akcija se brise ili je vise nema, ne ulazi u statistiku
                continue;
            }

            citanjaRezervacija.Add(Db.SetMembersAsync(RedisKeys.SaleOrders(saleIds[i].ToString())));
        }
        var rezervacijePoAkcijama = await Task.WhenAll(citanjaRezervacija);

        // isto i za statuse rezervacija, svi odjednom
        var citanjaStatusa = new List<Task<RedisValue>>();
        foreach (var rezervacije in rezervacijePoAkcijama)
        {
            foreach (var idRezervacije in rezervacije)
            {
                string kljucRezervacije = RedisKeys.OrderHash(idRezervacije.ToString());
                citanjaStatusa.Add(Db.HashGetAsync(kljucRezervacije, OrderFields.Status));
            }
        }
        var statusi = await Task.WhenAll(citanjaStatusa);

        foreach (var statusRezervacije in statusi)
        {
            // obrisana rezervacija nema status, pa je nijedan if ne uhvati
            if (statusRezervacije == OrderStatuses.CekaPreuzimanje)
                ceka++;
            else if (statusRezervacije == OrderStatuses.Preuzeto)
                preuzeto++;
            else if (statusRezervacije == OrderStatuses.Isteklo)
                isteklo++;
        }

        // rezervisano jos stoji u radnji, skida se tek kad kupac preuzme
        preostalo += ceka;

        int ukupno = ceka + preuzeto + isteklo;
        int zavrseniVauceri = preuzeto + isteklo;

        // ako nema nijednog zavrsenog vaucera ostaje 0, da ne delimo nulom
        decimal procenat = 0;
        if (zavrseniVauceri > 0)
        {
            decimal tacanProcenat = 100m * preuzeto / zavrseniVauceri;
            procenat = Math.Round(tacanProcenat, 2, MidpointRounding.AwayFromZero);
        }

        return new StatsResponse(aktivne, zavrsene, ukupno, ceka, preuzeto, isteklo, preostalo, procenat);
    }

    private async Task<Sale?> ReadSaleAsync(string id)
    {
        // oba citanja krecu odmah, da tajmer ne ceka da stigne akcija
        var citanjePolja = Db.HashGetAllAsync(RedisKeys.SaleHash(id));
        var citanjeTajmera = Db.KeyTimeToLiveAsync(RedisKeys.SaleTimer(id));

        var fields = (await citanjePolja).ToStringDictionary();
        var ttl = await citanjeTajmera;
        if (fields.Count == 0)
            return null;

        return new Sale(
            id,
            fields[SaleFields.Naziv],
            fields.GetValueOrDefault(SaleFields.Opis, ""),
            Dec(fields[SaleFields.StaraCena]),
            Dec(fields[SaleFields.AkcijskaCena]),
            int.Parse(fields[SaleFields.PocetnaKolicina]),
            int.Parse(fields[SaleFields.DostupnaKolicina]),
            fields[SaleFields.RadnjaAdresa],
            fields[SaleFields.Status],
            ttl is null ? 0 : (long)ttl.Value.TotalSeconds);
    }

    public async Task<List<Sale>> GetActiveSalesAsync(string? prodavac)
    {
        bool zaKupca = false;
        RedisValue[] ids;
        if (string.IsNullOrWhiteSpace(prodavac))
        {
            // kupac, njemu trebaju sve aktivne
            zaKupca = true;
            ids = await Db.SetMembersAsync(RedisKeys.ActiveSales);
        }
        else
        {
            // redis sam nadje akcije koje su i aktivne i od tog prodavca
            ids = await Db.SetCombineAsync(SetOperation.Intersect, RedisKeys.ActiveSales, RedisKeys.SellerSales(prodavac));
        }

        // sve akcije citamo odjednom, ne jednu po jednu
        var citanja = new List<Task<Sale?>>();
        foreach (var id in ids)
            citanja.Add(ReadSaleAsync(id.ToString()));
        var procitaneAkcije = await Task.WhenAll(citanja);

        var list = new List<Sale>();
        foreach (var sale in procitaneAkcije)
        {
            if (sale is not { Status: SaleStatuses.Aktivno })
                continue;

            // sve je prodato i preuzeto, kupcu nema vise sta da se prikaze
            // prodavac je i dalje vidi, da moze da dopuni zalihu
            if (zaKupca && sale.DostupnaKolicina <= 0 && !await ImaVauceraNaCekanjuAsync(sale.Id))
                continue;

            list.Add(sale);
        }

        return list.OrderBy(s => s.TtlSeconds).ToList();
    }

    // da li neko jos treba da dodje po svoj artikal
    private async Task<bool> ImaVauceraNaCekanjuAsync(string idAkcije)
    {
        var rezervacije = await Db.SetMembersAsync(RedisKeys.SaleOrders(idAkcije));

        foreach (var idRezervacije in rezervacije)
        {
            string kljucRezervacije = RedisKeys.OrderHash(idRezervacije.ToString());
            var status = await Db.HashGetAsync(kljucRezervacije, OrderFields.Status);

            if (status == OrderStatuses.CekaPreuzimanje)
                return true;
        }

        return false;
    }

    public async Task<ServiceResult<Sale>> GetByIdAsync(string id)
    {
        var sale = await ReadSaleAsync(id);
        return sale is null
            ? new ServiceResult<Sale>(404, Error: "Akcija ne postoji.")
            : new ServiceResult<Sale>(200, sale);
    }

    public static string? Validate(CreateSaleRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Naziv))
            return "Naziv je obavezan.";

        if (string.IsNullOrWhiteSpace(req.RadnjaAdresa))
            return "Adresa radnje je obavezna.";

        if (string.IsNullOrWhiteSpace(req.Prodavac))
            return "Prodavac je obavezan.";

        if (req.StaraCena <= 0 || req.AkcijskaCena <= 0)
            return "Cene moraju biti veće od 0.";

        if (req.AkcijskaCena >= req.StaraCena)
            return "Akcijska cena mora biti manja od stare.";

        if (req.PocetnaKolicina <= 0)
            return "Količina mora biti veća od 0.";

        if (req.TrajanjeMin is < 1 or > 1440)
            return "Trajanje mora biti od 1 do 1440 minuta.";

        return null;
    }
}
