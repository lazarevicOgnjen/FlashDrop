using StackExchange.Redis;


namespace FlashDrop.Server.Services;

public sealed class RedisSaleService(IConnectionMultiplexer redis, RedisEventService events)
{
    private IDatabase Db=>redis.GetDatabase();

    public async Task<ServiceResult<Sale>> CreateAsync(CreateSaleRequest req)
    {
        var error=Validate(req);
        if (error is not null)
            return new ServiceResult<Sale>(400, Error: error);
        
        var id = Guid.NewGuid().ToString("N")[..8];
        var ttl = TimeSpan.FromMinutes(req.TrajanjeMin);
        var expiresAt = DateTimeOffset.UtcNow.Add(ttl).ToUnixTimeSeconds();
        var inv = CultureInfo.InvariantCulture;

        var tx = Db.CreateTransaction();
        _ = tx.HashSetAsync(RedisKeys.SaleHash(id),
        [
            new(SaleFields.Naziv, req.Naziv),
            new(SaleFields.Opis, req.Opis ?? ""),
            new(SaleFields.StaraCena, req.StaraCena.ToString(inv)),
            new(SaleFields.AkcijskaCena, req.AkcijskaCena.ToString(inv)),
            new(SaleFields.PocetnaKolicina, req.PocetnaKolicina),
            new(SaleFields.DostupnaKolicina, req.PocetnaKolicina),
            new(SaleFields.RadnjaAdresa, req.RadnjaAdresa),
            new(SaleFields.Status, SaleStatuses.Aktivno),
            new(SaleFields.ExpiresAt, expiresAt),
        ]);

        _=tx.StringSetAsync(RedisKeys.SaleTimer(id),"1",ttl);
        _=tx.SortedSetAddAsync(RedisKeys.ActiveSales, id, expiresAt);

        if(!await tx.ExecuteAsync())
            return new ServiceResult<Sale>(500,Error:"Upis u Redi nije uspeo");

        await events.PublishAsync(new SaleEventMessage(SaleEventTypes.SaleCreated, id));
        var sale = new Sale(id, req.Naziv, req.Opis ?? "", req.StaraCena, req.AkcijskaCena,
            req.PocetnaKolicina, req.PocetnaKolicina, req.RadnjaAdresa,
            SaleStatuses.Aktivno, (long)ttl.TotalSeconds);

        return new ServiceResult<Sale>(201, sale);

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
            decimal.Parse(fields[SaleFields.StaraCena]),
            decimal.Parse(fields[SaleFields.AkcijskaCena]),
            int.Parse(fields[SaleFields.PocetnaKolicina]),
            int.Parse(fields[SaleFields.DostupnaKolicina]),
            fields[SaleFields.RadnjaAdresa],
            fields[SaleFields.Status],
            ttl is null ? 0 : (long)ttl.Value.TotalSeconds);
    }

    public async Task<ServiceResult<List<Sale>>> GetAllAsync()
    {
        var ids = await Db.SortedSetRangeByRankAsync(RedisKeys.ActiveSales);
        var list = new List<Sale>();

        foreach (var id in ids)
        {
            var sale = await ReadSaleAsync(id.ToString());
            if (sale is not null)
                list.Add(sale);
        }

        return new ServiceResult<List<Sale>>(200, list);
    }

    public async Task<ServiceResult<Sale>> GetByIdAsync(string id)
    {
        var sale = await ReadSaleAsync(id);
        if(sale is null)
            return new ServiceResult<Sale>(404, Error: "Akcija ne postoji.");
        else
            return new ServiceResult<Sale>(200, sale);
        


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