using System.Threading.Channels;
using StackExchange.Redis;

namespace FlashDrop.Server.Services;

public sealed class RedisExpirationWorker(
    IConnectionMultiplexer redis,
    RedisSaleService sales,
    ILogger<RedisExpirationWorker> logger) : BackgroundService
{
    private static readonly RedisChannel Expired = RedisChannel.Literal(RedisKeys.ExpiredChannel);
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (redis.IsConnected)
                {
                    // ilija, pocetni podaci se ubace samo prvi put
                    await sales.SeedDataAsync();
                    await ListenAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Prekid obrade Redis isteka. Ponovni pokušaj za 3 s.");
            }

            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        var subscriber = redis.GetSubscriber();
        var queue = Channel.CreateBounded<(string Kind, string Id)>(1024);

        void OnExpired(RedisChannel _, RedisValue key)
        {
            var parts = key.ToString().Split(':');
            if (parts is not [RedisKeys.SalePrefix or RedisKeys.PickupPrefix, var id, RedisKeys.TimerSuffix]
                || string.IsNullOrWhiteSpace(id))
                return;

            if (!queue.Writer.TryWrite((parts[0], id)))
                logger.LogWarning("Red je pun. Periodična provera pokriva propušteni istek.");
        }

        try
        {
            await subscriber.SubscribeAsync(Expired, OnExpired).WaitAsync(ct);
            logger.LogInformation("Aktivna pretplata na {Channel}.", Expired);

            await ScanAsync(ct);
            using var timer = new PeriodicTimer(ScanInterval);
            var tick = timer.WaitForNextTickAsync(ct).AsTask();
            var next = queue.Reader.ReadAsync(ct).AsTask();
            while (!ct.IsCancellationRequested)
            {
                await Task.WhenAny(tick, next);
                if (tick.IsCompleted)
                {
                    if (!await tick) break;
                    await ScanAsync(ct);
                    tick = timer.WaitForNextTickAsync(ct).AsTask();
                }

                if (next.IsCompleted)
                {
                    var (kind, id) = await next;
                    try
                    {
                        if (kind == RedisKeys.SalePrefix)
                            await HandleSaleAsync(id, deleting: false);
                        else
                            await HandlePickupAsync(id);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not RedisConnectionException)
                    {
                        logger.LogError(ex, "Greška pri obradi isteka za {Kind}:{Id}.", kind, id);
                    }

                    next = queue.Reader.ReadAsync(ct).AsTask();
                }
            }
        }
        finally
        {
            queue.Writer.TryComplete();
            try
            {
                await subscriber.UnsubscribeAsync(Expired, OnExpired);
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                logger.LogWarning(ex, "Greška pri odjavi workera sa {Channel}.", Expired);
            }
        }
    }

    private async Task ScanAsync(CancellationToken ct)
    {
        var server = redis.GetServer(redis.GetEndPoints()[0]);
        var db = redis.GetDatabase();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var prefix in new[] { RedisKeys.SalePrefix, RedisKeys.OrderPrefix })
        {
            var keys = server.KeysAsync(RedisKeys.Database, $"{prefix}:*", pageSize: 100);
            await foreach (var key in keys.WithCancellation(ct))
            {
                ct.ThrowIfCancellationRequested();

                var keyName = key.ToString();
                if (!seen.Add(keyName))
                    continue;

                if (keyName.Split(':') is not [_, var id] || string.IsNullOrWhiteSpace(id))
                    continue;

                try
                {
                    if (await db.KeyTypeAsync(key) != RedisType.Hash)
                        continue;

                    if (prefix == RedisKeys.SalePrefix)
                    {
                        var status = await db.HashGetAsync(key, SaleFields.Status);
                        if (status == SaleStatuses.Brisanje)
                            await HandleSaleAsync(id, deleting: true);
                        else if (status == SaleStatuses.Aktivno && !await db.KeyExistsAsync(RedisKeys.SaleTimer(id)))
                            await HandleSaleAsync(id, deleting: false);
                    }
                    else if (await db.HashGetAsync(key, OrderFields.Status) == OrderStatuses.CekaPreuzimanje
                        && !await db.KeyExistsAsync(RedisKeys.PickupTimer(id)))
                    {
                        await HandlePickupAsync(id);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not RedisConnectionException)
                {
                    logger.LogError(ex, "Greška pri obradi ključa {Key} tokom periodične provere.", keyName);
                }
            }
        }
    }

    private async Task HandleSaleAsync(string id, bool deleting)
    {
        // ilija
        if (deleting)
        {
            // brisanje je ostalo na pola, guramo ga do kraja
            logger.LogInformation("Akcija {SaleId} — nedovršeno brisanje.", id);
            await sales.ResumeDeletionAsync(id);
        }
        else
        {
            // akciji je isteklo vreme, zatvaramo je
            logger.LogInformation("Akcija {SaleId} — istek tajmera.", id);
            await sales.CloseExpiredSaleAsync(id);
        }
    }

    private Task HandlePickupAsync(string id)
    {
        logger.LogInformation("Vaučer {OrderId} — istek tajmera.", id);
        // stefan
        return Task.CompletedTask;
    }
}
