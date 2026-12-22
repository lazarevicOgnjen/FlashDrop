using StackExchange.Redis;
using Order = FlashDrop.Server.Order;

namespace FlashDrop.Server.Services;

public sealed class RedisOrderService(IConnectionMultiplexer redis, RedisEventService events)
{
    private const int MinRok = 30;
    private const int MaxRok = 1440;
    private const int MaxPokusaja = 30;

    private IDatabase Db => redis.GetDatabase();

    public async Task<ServiceResult<Order>> ReserveAsync(string idAkcije, ReserveRequest zahtev)
    {
        var kupac = zahtev.KupacIme?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(kupac))
            return Greska<Order>(400, "Ime kupca je obavezno.");

        if (zahtev.IzabraniRokMin is < MinRok or > MaxRok)
            return Greska<Order>(400, $"Rok preuzimanja mora biti od {MinRok} do {MaxRok} minuta.");

        if (!await Db.KeyExistsAsync(RedisKeys.User(UserRoles.Kupac, kupac)))
            return Greska<Order>(404, "Kupac ne postoji.");

        var kljucAkcije = RedisKeys.SaleHash(idAkcije);
        var tajmerAkcije = RedisKeys.SaleTimer(idAkcije);

        var idRezervacije = Guid.NewGuid().ToString("N");
        var kljucRezervacije = RedisKeys.OrderHash(idRezervacije);

        for (var pokusaj = 0; pokusaj < MaxPokusaja; pokusaj++)
        {
            var akcija = await Db.HashGetAsync(kljucAkcije,
                new RedisValue[] { SaleFields.Status, SaleFields.DostupnaKolicina });

            if (akcija[0].IsNull)
                return Greska<Order>(404, "Akcija ne postoji.");
            if (akcija[0] != SaleStatuses.Aktivno || !await Db.KeyExistsAsync(tajmerAkcije))
                return Greska<Order>(409, "Akcija nije aktivna.");

            var zaliha = akcija[1];
            if ((long)zaliha <= 0)
                return Greska<Order>(409, "Nema više artikala na zalihi.");

            var rok = DateTimeOffset.UtcNow.AddMinutes(zahtev.IzabraniRokMin);
            var vaucer = "FD-" + idRezervacije;

            var transakcija = Db.CreateTransaction();
            transakcija.AddCondition(Condition.HashEqual(kljucAkcije, SaleFields.Status, SaleStatuses.Aktivno));
            transakcija.AddCondition(Condition.HashEqual(kljucAkcije, SaleFields.DostupnaKolicina, zaliha));
            transakcija.AddCondition(Condition.KeyExists(tajmerAkcije));
            transakcija.AddCondition(Condition.KeyNotExists(kljucRezervacije));

            _ = transakcija.HashDecrementAsync(kljucAkcije, SaleFields.DostupnaKolicina);
            _ = transakcija.HashSetAsync(kljucRezervacije,
            [
                new(OrderFields.SaleId, idAkcije),
                new(OrderFields.KupacIme, kupac),
                new(OrderFields.VaucerKod, vaucer),
                new(OrderFields.IzabraniRokMin, zahtev.IzabraniRokMin),
                new(OrderFields.Status, OrderStatuses.CekaPreuzimanje),
                new(OrderFields.ExpiresAt, rok.ToUnixTimeMilliseconds()),
            ]);
            _ = transakcija.SetAddAsync(RedisKeys.SaleOrders(idAkcije), idRezervacije);
            _ = transakcija.StringSetAsync(RedisKeys.PickupTimer(idRezervacije), "1");
            _ = transakcija.KeyExpireAsync(RedisKeys.PickupTimer(idRezervacije),
                DateTimeOffset.FromUnixTimeMilliseconds(rok.ToUnixTimeMilliseconds()).UtcDateTime);

            if (await transakcija.ExecuteAsync())
            {
                await Javi(SaleEventTypes.OrderReserved, idAkcije, idRezervacije);
                var ttl = (long)TimeSpan.FromMinutes(zahtev.IzabraniRokMin).TotalSeconds;
                return new ServiceResult<Order>(201, new Order(idRezervacije, idAkcije, kupac, vaucer,
                    zahtev.IzabraniRokMin, OrderStatuses.CekaPreuzimanje, ttl));
            }

            await Sacekaj();
        }

        return Greska<Order>(409, "Akcija se istovremeno menja. Pokušajte ponovo.");
    }

    public async Task<ServiceResult<Order>> GetOrderAsync(string idRezervacije)
    {
        var order = await ProcitajAsync(idRezervacije);
        return order is null
            ? Greska<Order>(404, "Rezervacija ne postoji.")
            : new ServiceResult<Order>(200, order);
    }

    public async Task<ServiceResult<List<Order>>> GetOrdersBySaleAsync(string idAkcije)
    {
        var status = await Db.HashGetAsync(RedisKeys.SaleHash(idAkcije), SaleFields.Status);
        if (status.IsNull || status == SaleStatuses.Brisanje)
            return Greska<List<Order>>(404, "Akcija ne postoji.");

        var lista = new List<Order>();
        foreach (var id in await Db.SetMembersAsync(RedisKeys.SaleOrders(idAkcije)))
        {
            var order = await ProcitajAsync(id.ToString());
            if (order is not null)
                lista.Add(order);
        }

        return new ServiceResult<List<Order>>(200, lista
            .OrderBy(o => o.Status == OrderStatuses.CekaPreuzimanje ? 0 : 1)
            .ThenBy(o => o.TtlSeconds)
            .ThenBy(o => o.Id)
            .ToList());
    }

    public async Task<ServiceResult<bool>> CancelAsync(string idRezervacije)
    {
        var kljucRezervacije = RedisKeys.OrderHash(idRezervacije);
        var tajmerVaucera = RedisKeys.PickupTimer(idRezervacije);

        for (var pokusaj = 0; pokusaj < MaxPokusaja; pokusaj++)
        {
            var rezervacija = await Db.HashGetAsync(kljucRezervacije,
                new RedisValue[] { OrderFields.Status, OrderFields.SaleId });

            if (rezervacija[0].IsNull)
                return Greska<bool>(404, "Rezervacija ne postoji.");
            if (rezervacija[0] != OrderStatuses.CekaPreuzimanje || !await Db.KeyExistsAsync(tajmerVaucera))
                return Greska<bool>(409, "Rezervacija više ne može da se otkaže.");

            var idAkcije = rezervacija[1].ToString();
            var (statusAkcije, vracaSe) = await StanjeAkcijeAsync(idAkcije);
            if (statusAkcije.IsNull || statusAkcije == SaleStatuses.Brisanje)
                return Greska<bool>(409, "Akcija se briše.");

            var transakcija = Db.CreateTransaction();
            transakcija.AddCondition(Condition.HashEqual(kljucRezervacije, OrderFields.Status, OrderStatuses.CekaPreuzimanje));
            transakcija.AddCondition(Condition.KeyExists(tajmerVaucera));
            UslovZaAkciju(transakcija, idAkcije, statusAkcije, vracaSe);

            _ = transakcija.KeyDeleteAsync(new RedisKey[] { kljucRezervacije, tajmerVaucera });
            _ = transakcija.SetRemoveAsync(RedisKeys.SaleOrders(idAkcije), idRezervacije);
            if (vracaSe)
                _ = transakcija.HashIncrementAsync(RedisKeys.SaleHash(idAkcije), SaleFields.DostupnaKolicina);

            if (await transakcija.ExecuteAsync())
            {
                await Javi(SaleEventTypes.OrderCancelled, idAkcije, idRezervacije);
                return new ServiceResult<bool>(204, true);
            }

            await Sacekaj();
        }

        return Greska<bool>(409, "Rezervacija se istovremeno menja. Pokušajte ponovo.");
    }

    public async Task ExpireOrderAsync(string idRezervacije)
    {
        var kljucRezervacije = RedisKeys.OrderHash(idRezervacije);
        var tajmerVaucera = RedisKeys.PickupTimer(idRezervacije);

        for (var pokusaj = 0; pokusaj < MaxPokusaja; pokusaj++)
        {
            var rezervacija = await Db.HashGetAsync(kljucRezervacije,
                new RedisValue[] { OrderFields.Status, OrderFields.SaleId });

            if (rezervacija[0] != OrderStatuses.CekaPreuzimanje || await Db.KeyExistsAsync(tajmerVaucera))
                return;

            var idAkcije = rezervacija[1].ToString();
            var (statusAkcije, vracaSe) = await StanjeAkcijeAsync(idAkcije);
            if (statusAkcije.IsNull || statusAkcije == SaleStatuses.Brisanje)
                return;

            var transakcija = Db.CreateTransaction();
            transakcija.AddCondition(Condition.HashEqual(kljucRezervacije, OrderFields.Status, OrderStatuses.CekaPreuzimanje));
            transakcija.AddCondition(Condition.KeyNotExists(tajmerVaucera));
            UslovZaAkciju(transakcija, idAkcije, statusAkcije, vracaSe);

            _ = transakcija.HashSetAsync(kljucRezervacije, OrderFields.Status, OrderStatuses.Isteklo);
            if (vracaSe)
                _ = transakcija.HashIncrementAsync(RedisKeys.SaleHash(idAkcije), SaleFields.DostupnaKolicina);

            if (await transakcija.ExecuteAsync())
            {
                await Javi(SaleEventTypes.OrderExpired, idAkcije, idRezervacije);
                return;
            }

            await Sacekaj();
        }
    }

    public async Task<ServiceResult<Order>> PickupAsync(string idRezervacije)
    {
        var kljucRezervacije = RedisKeys.OrderHash(idRezervacije);
        var tajmerVaucera = RedisKeys.PickupTimer(idRezervacije);

        for (var pokusaj = 0; pokusaj < MaxPokusaja; pokusaj++)
        {
            var polja = (await Db.HashGetAllAsync(kljucRezervacije)).ToStringDictionary();
            if (polja.Count == 0)
                return Greska<Order>(404, "Rezervacija ne postoji.");
            if (polja[OrderFields.Status] == OrderStatuses.Preuzeto)
                return Greska<Order>(409, "Vaučer je već preuzet.");
            if (polja[OrderFields.Status] != OrderStatuses.CekaPreuzimanje || !await Db.KeyExistsAsync(tajmerVaucera))
                return Greska<Order>(409, "Vaučer je istekao.");

            var idAkcije = polja[OrderFields.SaleId];
            var kljucAkcije = RedisKeys.SaleHash(idAkcije);

            var statusAkcije = await Db.HashGetAsync(kljucAkcije, SaleFields.Status);
            if (statusAkcije.IsNull || statusAkcije == SaleStatuses.Brisanje)
                return Greska<Order>(409, "Akcija se briše.");

            var transakcija = Db.CreateTransaction();
            transakcija.AddCondition(Condition.HashEqual(kljucRezervacije, OrderFields.Status, OrderStatuses.CekaPreuzimanje));
            transakcija.AddCondition(Condition.KeyExists(tajmerVaucera));
            transakcija.AddCondition(Condition.HashEqual(kljucAkcije, SaleFields.Status, statusAkcije));

            _ = transakcija.HashSetAsync(kljucRezervacije, OrderFields.Status, OrderStatuses.Preuzeto);
            _ = transakcija.KeyDeleteAsync(tajmerVaucera);
            _ = transakcija.SortedSetIncrementAsync(RedisKeys.Trending, idAkcije, 1);

            if (await transakcija.ExecuteAsync())
            {
                await Javi(SaleEventTypes.OrderPickedUp, idAkcije, idRezervacije);
                polja[OrderFields.Status] = OrderStatuses.Preuzeto;
                return new ServiceResult<Order>(200, NapraviOrder(idRezervacije, polja, 0));
            }

            await Sacekaj();
        }

        return Greska<Order>(409, "Rezervacija se istovremeno menja. Pokušajte ponovo.");
    }

    private async Task<Order?> ProcitajAsync(string idRezervacije)
    {
        var kljuc = RedisKeys.OrderHash(idRezervacije);
        var polja = (await Db.HashGetAllAsync(kljuc)).ToStringDictionary();
        if (polja.Count == 0)
            return null;

        long sekunde = 0;
        if (polja[OrderFields.Status] == OrderStatuses.CekaPreuzimanje)
        {
            var ttl = await Db.KeyTimeToLiveAsync(RedisKeys.PickupTimer(idRezervacije));
            if (ttl is null)
            {
                await ExpireOrderAsync(idRezervacije);
                polja = (await Db.HashGetAllAsync(kljuc)).ToStringDictionary();
                if (polja.Count == 0)
                    return null;

                if (polja[OrderFields.Status] == OrderStatuses.CekaPreuzimanje)
                    polja[OrderFields.Status] = OrderStatuses.Isteklo;
            }
            else
            {
                sekunde = Math.Max(0, (long)ttl.Value.TotalSeconds);
            }
        }

        return NapraviOrder(idRezervacije, polja, sekunde);
    }

    private static Order NapraviOrder(string idRezervacije, Dictionary<string, string> polja, long sekunde) =>
        new(
            idRezervacije,
            polja[OrderFields.SaleId],
            polja[OrderFields.KupacIme],
            polja[OrderFields.VaucerKod],
            int.Parse(polja[OrderFields.IzabraniRokMin]),
            polja[OrderFields.Status],
            sekunde);

    private async Task<(RedisValue Status, bool VracaSe)> StanjeAkcijeAsync(string idAkcije)
    {
        var status = await Db.HashGetAsync(RedisKeys.SaleHash(idAkcije), SaleFields.Status);
        var aktivna = status == SaleStatuses.Aktivno && await Db.KeyExistsAsync(RedisKeys.SaleTimer(idAkcije));
        return (status, aktivna);
    }

    private static void UslovZaAkciju(ITransaction transakcija, string idAkcije, RedisValue status, bool aktivna)
    {
        transakcija.AddCondition(Condition.HashEqual(RedisKeys.SaleHash(idAkcije), SaleFields.Status, status));
        transakcija.AddCondition(aktivna
            ? Condition.KeyExists(RedisKeys.SaleTimer(idAkcije))
            : Condition.KeyNotExists(RedisKeys.SaleTimer(idAkcije)));
    }

    private Task Javi(string tip, string idAkcije, string idRezervacije) =>
        events.PublishAsync(new SaleEventMessage(tip, idAkcije, idRezervacije));

    private static Task Sacekaj() => Task.Delay(Random.Shared.Next(2, 20));

    private static ServiceResult<T> Greska<T>(int kod, string poruka) => new(kod, Error: poruka);
}
