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

        var id = Guid.NewGuid().ToString("N")[..8];

        var tx = Db.CreateTransaction();
        DodajAkciju(tx, id, req);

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
            new(SaleFields.Status, SaleStatuses.Aktivno),
            new(SaleFields.ExpiresAt, rok),
        ]);
        _ = transakcija.StringSetAsync(RedisKeys.SaleTimer(idAkcije), "1", trajanje);
        _ = transakcija.SetAddAsync(RedisKeys.ActiveSales, idAkcije);
    }

    public async Task<ServiceResult<Sale>> ExtendSaleAsync(string idAkcije, int minuti)
    {
        // ne moze produzenje za 0 minuta ili za tri dana, ajde bre
        if (minuti is < 1 or > 1440)
            return new ServiceResult<Sale>(400, Error: "Produženje mora biti od 1 do 1440 minuta.");

        var kljucAkcije = RedisKeys.SaleHash(idAkcije);
        var kljucTajmera = RedisKeys.SaleTimer(idAkcije);

        // probamo do 10 puta, ako neko drugi bas tad cacka istu akciju
        for (var pokusaj = 0; pokusaj < 10; pokusaj++)
        {
            var vrednosti = await Db.HashGetAsync(kljucAkcije, new RedisValue[] { SaleFields.Status, SaleFields.ExpiresAt });
            if (vrednosti[0].IsNull)
                return new ServiceResult<Sale>(404, Error: "Akcija ne postoji.");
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
            // nije proslo, neko nas preduhitrio, idemo ispocetka
        }

        // 10 puta zaredom neko upada, odustajemo
        return new ServiceResult<Sale>(409, Error: "Akcija se istovremeno menja. Pokušajte ponovo.");
    }

    public async Task<ServiceResult<bool>> DeleteSaleAsync(string idAkcije)
    {
        var kljucAkcije = RedisKeys.SaleHash(idAkcije);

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
        if (await Db.HashGetAsync(kljucAkcije, SaleFields.Status) != SaleStatuses.Brisanje)
            return;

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

        var patike = new CreateSaleRequest("Patike", "Patike za trčanje", 10000, 5000, 5, "Obrenovićeva 10, Niš", 120);
        var slusalice = new CreateSaleRequest("Slušalice", "Bežične slušalice", 6000, 3500, 10, "Vožda Karađorđa 5, Niš", 360);
        var ranac = new CreateSaleRequest("Ranac", "Ranac za laptop", 4500, 2700, 8, "Bulevar Nemanjića 20, Niš", 1440);

        DodajAkciju(transakcija, "demo1", patike);
        DodajAkciju(transakcija, "demo2", slusalice);
        DodajAkciju(transakcija, "demo3", ranac);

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
        // prvih 10 akcija, od najvise preuzimanja ka najmanje
        var redosled = StackExchange.Redis.Order.Descending;
        var najbolje = await Db.SortedSetRangeByRankWithScoresAsync(RedisKeys.Trending, 0, 9, redosled);

        var lista = new List<TrendingItem>();

        foreach (var stavka in najbolje)
        {
            string idAkcije = stavka.Element.ToString();
            string keyAction = RedisKeys.SaleHash(idAkcije);

            // u rang listi stoji samo id, pa naziv uzimamo iz same akcije
            var naziv = await Db.HashGetAsync(keyAction, SaleFields.Naziv);
            var statusAction = await Db.HashGetAsync(keyAction, SaleFields.Status);

            // akcija je obrisana ili se bas sad brise, preskacemo je
            if (naziv.IsNull || statusAction == SaleStatuses.Brisanje)
                continue;

            lista.Add(new TrendingItem(idAkcije, naziv.ToString(), stavka.Score));
        }

        return lista;
    }

    public async Task<StatsResponse> GetStatsAsync()
    {
        int aktivne = 0;
        int zavrsene = 0;
        int ceka = 0;
        int preuzeto = 0;
        int isteklo = 0;
        long preostalo = 0;

        var saleIds = await NadjiSveAkcijeAsync();

        foreach (string idAkcije in saleIds)
        {
            string keyAction = RedisKeys.SaleHash(idAkcije);
            var statusAction = await Db.HashGetAsync(keyAction, SaleFields.Status);

            if (statusAction == SaleStatuses.Aktivno)
            {
                aktivne++;

                // brojimo samo robu koja jos moze da se rezervise
                var kolicina = await Db.HashGetAsync(keyAction, SaleFields.DostupnaKolicina);
                preostalo += (long)kolicina;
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

            // sad prodjemo kroz rezervacije te akcije
            var rezervacije = await Db.SetMembersAsync(RedisKeys.SaleOrders(idAkcije));

            foreach (var idRezervacije in rezervacije)
            {
                string kljucRezervacije = RedisKeys.OrderHash(idRezervacije.ToString());
                var statusRezervacije = await Db.HashGetAsync(kljucRezervacije, OrderFields.Status);

                // obrisana rezervacija nema status, pa je nijedan if ne uhvati
                if (statusRezervacije == OrderStatuses.CekaPreuzimanje)
                    ceka++;
                else if (statusRezervacije == OrderStatuses.Preuzeto)
                    preuzeto++;
                else if (statusRezervacije == OrderStatuses.Isteklo)
                    isteklo++;
            }
        }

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

    // vraca id svake akcije, i aktivne i zavrsene
    private async Task<HashSet<string>> NadjiSveAkcijeAsync()
    {
        // HashSet jer redis pri pretrazi ume isti kljuc da vrati dvaput
        var saleIds = new HashSet<string>();

        var server = redis.GetServer(redis.GetEndPoints()[0]);
        var kljucevi = server.KeysAsync(RedisKeys.Database, RedisKeys.SaleHash("*"));

        await foreach (var kljuc in kljucevi)
        {
            // sale:demo1 ima dva dela, a sale:demo1:timer tri i to nam ne treba
            string[] delovi = kljuc.ToString().Split(':');
            if (delovi.Length != 2)
                continue;

            // akcija je uvek hash, sve drugo je neko smece i preskacemo ga
            var tip = await Db.KeyTypeAsync(kljuc);
            if (tip == RedisType.Hash)
                saleIds.Add(delovi[1]);
        }

        return saleIds;
    }

    private async Task<Sale?> ReadSaleAsync(string id)
    {
        var fields = (await Db.HashGetAllAsync(RedisKeys.SaleHash(id))).ToStringDictionary();
        if (fields.Count == 0)
            return null;

        var ttl = await Db.KeyTimeToLiveAsync(RedisKeys.SaleTimer(id));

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

    public async Task<List<Sale>> GetActiveSalesAsync()
    {
        var ids = await Db.SetMembersAsync(RedisKeys.ActiveSales);
        var list = new List<Sale>();

        foreach (var id in ids)
        {
            var sale = await ReadSaleAsync(id.ToString());
            if (sale is { Status: SaleStatuses.Aktivno })
                list.Add(sale);
        }

        return list.OrderBy(s => s.TtlSeconds).ToList();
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
