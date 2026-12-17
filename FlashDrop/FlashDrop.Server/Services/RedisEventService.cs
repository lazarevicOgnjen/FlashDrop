using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using StackExchange.Redis;

namespace FlashDrop.Server.Services;

public sealed class RedisEventService(
    IConnectionMultiplexer redis,
    ILogger<RedisEventService> logger)
{
    private static readonly RedisChannel Sales = RedisChannel.Literal(RedisKeys.SalesChannel);

    public async Task PublishAsync(SaleEventMessage message)
    {
        try
        {
            var json = JsonSerializer.Serialize(message, JsonSerializerOptions.Web);
            await redis.GetSubscriber().PublishAsync(Sales, json);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Objava {Type} za akciju {SaleId} nije uspela.",
                message.Type, message.SaleId);
        }
    }

    public async IAsyncEnumerable<SaleEventMessage> StreamAsync(
        Func<CancellationToken, Task> onSubscribed,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var subscriber = redis.GetSubscriber();
        var queue = Channel.CreateBounded<RedisValue>(new BoundedChannelOptions(128)
        {
            SingleReader = true
        });

        void OnMessage(RedisChannel _, RedisValue value)
        {
            if (!queue.Writer.TryWrite(value))
                queue.Writer.TryComplete();
        }

        try
        {
            await subscriber.SubscribeAsync(Sales, OnMessage).WaitAsync(ct);
            await onSubscribed(ct);
            await foreach (var value in queue.Reader.ReadAllAsync(ct))
            {
                SaleEventMessage? message;
                try
                {
                    message = JsonSerializer.Deserialize<SaleEventMessage>(
                        value.ToString(), JsonSerializerOptions.Web);
                }
                catch (JsonException)
                {
                    logger.LogWarning("Preskočen neispravan JSON na {Channel}.", Sales);
                    continue;
                }

                if (message is not null && !string.IsNullOrWhiteSpace(message.SaleId)
                    && !string.IsNullOrWhiteSpace(message.Type))
                {
                    yield return message;
                }
            }
        }
        finally
        {
            queue.Writer.TryComplete();
            try
            {
                await subscriber.UnsubscribeAsync(Sales, OnMessage);
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                logger.LogWarning(ex, "Greška pri odjavi SSE klijenta.");
            }
        }
    }
}
