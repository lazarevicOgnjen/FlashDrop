namespace FlashDrop.Server;

public sealed record CreateSaleRequest(
    string Naziv, string Opis, decimal StaraCena, decimal AkcijskaCena,
    int PocetnaKolicina, string RadnjaAdresa, int TrajanjeMin, string Prodavac);

public sealed record ExtendSaleRequest(int Minuti);
public sealed record ChangeStockRequest(int Promena);
public sealed record ReserveRequest(string KupacIme, int IzabraniRokMin);
public sealed record LoginRequest(string Username);
public sealed record LoginResponse(string Username, string Role);

public sealed record Sale(
    string Id, string Naziv, string Opis, decimal StaraCena, decimal AkcijskaCena,
    int PocetnaKolicina, int DostupnaKolicina, string RadnjaAdresa,
    string Status, long TtlSeconds);

public sealed record Order(
    string Id, string SaleId, string KupacIme, string VaucerKod,
    int IzabraniRokMin, string Status, long TtlSeconds);

public sealed record TrendingItem(string SaleId, string Naziv, double Score);

public sealed record StatsResponse(
    int AktivneAkcije, int ZavrseneAkcije, int UkupnoRezervacija,
    int CekaPreuzimanje, int PreuzetoVaucera, int IstekloVaucera,
    long PreostaloArtikala, decimal ProcenatRealizacije);

public sealed record SaleEventMessage(string Type, string SaleId, string? OrderId = null);
public sealed record ApiError(string Message);

public sealed record ServiceResult<T>(int StatusCode, T? Data = default, string? Error = null);

public static class RedisKeys
{
    public const int Database = 0;
    public const string ActiveSales = "sales:active";
    public const string Trending = "sales:trending";
    public const string Seeded = "app:seeded";
    public const string SalesChannel = "channel:sales";
    public const string ExpiredChannel = "__keyevent@0__:expired";

    public const string SalePrefix = "sale";
    public const string PickupPrefix = "pickup";
    public const string OrderPrefix = "order";
    public const string TimerSuffix = "timer";

    public static string SaleHash(string id) => $"{SalePrefix}:{id}";
    public static string SaleTimer(string id) => $"{SaleHash(id)}:{TimerSuffix}";
    public static string SaleOrders(string id) => $"{SaleHash(id)}:orders";
    public static string SellerSales(string username) => $"seller:{username}:sales";
    public static string OrderHash(string id) => $"{OrderPrefix}:{id}";
    public static string PickupTimer(string id) => $"{PickupPrefix}:{id}:{TimerSuffix}";
    public static string User(string role, string username) => $"user:{role}:{username}";
    public static string UserPattern(string username) => $"user:*:{username}";
}

public static class SaleFields
{
    public const string Naziv = "naziv";
    public const string Opis = "opis";
    public const string StaraCena = "stara_cena";
    public const string AkcijskaCena = "akcijska_cena";
    public const string PocetnaKolicina = "pocetna_kolicina";
    public const string DostupnaKolicina = "dostupna_kolicina";
    public const string RadnjaAdresa = "radnja_adresa";
    public const string Prodavac = "prodavac";
    public const string Status = "status";
    public const string ExpiresAt = "expires_at";
}

public static class OrderFields
{
    public const string SaleId = "sale_id";
    public const string KupacIme = "kupac_ime";
    public const string VaucerKod = "vaucer_kod";
    public const string IzabraniRokMin = "izabrani_rok_min";
    public const string Status = "status";
    public const string ExpiresAt = "expires_at";
}

public static class UserFields
{
    public const string Username = "username";
    public const string Role = "role";
}

public static class UserRoles
{
    public const string Kupac = "kupac";
    public const string Prodavac = "prodavac";
}

public static class SaleStatuses
{
    public const string Aktivno = "AKTIVNO";
    public const string Zavrseno = "ZAVRSENO";
    public const string Brisanje = "BRISANJE";
}

public static class OrderStatuses
{
    public const string CekaPreuzimanje = "CEKA_PREUZIMANJE";
    public const string Preuzeto = "PREUZETO";
    public const string Isteklo = "ISTEKLO";
}

public static class SaleEventTypes
{
    public const string SaleCreated = "saleCreated";
    public const string SaleExtended = "saleExtended";
    public const string SaleStockChanged = "saleStockChanged";
    public const string SaleDeleted = "saleDeleted";
    public const string SaleExpired = "saleExpired";
    public const string OrderReserved = "orderReserved";
    public const string OrderCancelled = "orderCancelled";
    public const string OrderExpired = "orderExpired";
    public const string OrderPickedUp = "orderPickedUp";
}
