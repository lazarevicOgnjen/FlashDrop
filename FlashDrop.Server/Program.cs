using System.Text.Json;
using FlashDrop.Server;
using FlashDrop.Server.Services;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);

builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
{
    var connection = builder.Configuration.GetConnectionString("Redis") ?? "localhost:6379";
    var options = ConfigurationOptions.Parse(connection);
    options.DefaultDatabase = RedisKeys.Database;
    options.AbortOnConnectFail = false;
    options.ConnectRetry = 3;
    options.ConnectTimeout = 3000;
    options.ReconnectRetryPolicy = new ExponentialRetry(1000);
    return ConnectionMultiplexer.Connect(options);
});

builder.Services.AddSingleton<RedisEventService>();
builder.Services.AddSingleton<RedisSaleService>();
builder.Services.AddSingleton<RedisOrderService>();
builder.Services.AddHostedService<RedisExpirationWorker>();

var app = builder.Build();

if (Directory.Exists(app.Environment.WebRootPath))
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}

app.MapGet("/health", async Task<IResult> (IConnectionMultiplexer redis, CancellationToken ct) =>
{
    if (redis.IsConnected)
    {
        try
        {
            await redis.GetDatabase().PingAsync().WaitAsync(TimeSpan.FromSeconds(2), ct);
            return TypedResults.Ok(new { status = "ok", redis = "connected" });
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            app.Logger.LogWarning(ex, "Redis nije odgovorio na PING.");
        }
    }

    return TypedResults.Json(new ApiError("Redis nije dostupan."),
        statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.MapGet("/api/stream", (RedisEventService events, HttpResponse response, CancellationToken ct) =>
{
    Task ConnectedAsync(CancellationToken token) => response.WriteAsync(": connected\n\n", token);
    return TypedResults.ServerSentEvents(events.StreamAsync(ConnectedAsync, ct));
});

app.MapPost("/api/sales", async (CreateSaleRequest req, RedisSaleService sales) =>
    ToHttp(await sales.CreateSaleAsync(req)));
    
// kupac dobija sve akcije, a prodavac samo svoje preko ?prodavac=ana
app.MapGet("/api/sales", async (string? prodavac, RedisSaleService sales) =>
    Results.Ok(await sales.GetActiveSalesAsync(prodavac)));

app.MapGet("/api/sales/{id}", async (string id, RedisSaleService sales) =>
    ToHttp(await sales.GetByIdAsync(id)));

// produzavanje akcije, salje se samo {"minuti":30}
app.MapPatch("/api/sales/{id}/extend", async (string id, string prodavac, ExtendSaleRequest zahtev, RedisSaleService sales) =>
    ToHttp(await sales.ExtendSaleAsync(id, zahtev.Minuti, prodavac)));

// izmena zalihe, {"promena":5} dodaje 5 komada, a {"promena":-2} skida 2
app.MapPatch("/api/sales/{id}/stock", async (string id, string prodavac, ChangeStockRequest zahtev, RedisSaleService sales) =>
    ToHttp(await sales.ChangeStockAsync(id, zahtev.Promena, prodavac)));

// brisanje akcije, 204 znaci uspelo i nema sta da se vrati
app.MapDelete("/api/sales/{id}", async (string id, string prodavac, RedisSaleService sales) =>
{
    var rezultat = await sales.DeleteSaleAsync(id, prodavac);
    return rezultat.Error is null ? Results.NoContent() : ToHttp(rezultat);
});

// prijava, salje se samo {"username":"ana"}
app.MapPost("/api/login", async (LoginRequest zahtev, RedisSaleService sales) =>
    ToHttp(await sales.LoginAsync(zahtev.Username)));

// rang lista akcija po broju preuzimanja
app.MapGet("/api/sales/trending", async (RedisSaleService sales) =>
    Results.Ok(await sales.GetTrendingAsync()));

// brojke za panel prodavca, samo za njegove akcije
app.MapGet("/api/stats", async (string prodavac, RedisSaleService sales) =>
    Results.Ok(await sales.GetStatsAsync(prodavac)));

app.MapPost("/api/sales/{id}/reserve", async (string id, ReserveRequest zahtev, RedisOrderService orders) =>
    ToHttp(await orders.ReserveAsync(id, zahtev)));

app.MapGet("/api/sales/{id}/orders", async (string id, RedisOrderService orders) =>
    ToHttp(await orders.GetOrdersBySaleAsync(id)));

app.MapGet("/api/orders/{orderId}", async (string orderId, RedisOrderService orders) =>
    ToHttp(await orders.GetOrderAsync(orderId)));

app.MapDelete("/api/orders/{orderId}", async (string orderId, RedisOrderService orders) =>
{
    var rezultat = await orders.CancelAsync(orderId);
    return rezultat.Error is null ? Results.NoContent() : ToHttp(rezultat);
});

app.MapPut("/api/orders/{orderId}/pickup", async (string orderId, RedisOrderService orders) =>
    ToHttp(await orders.PickupAsync(orderId)));

app.Run();


static IResult ToHttp<T>(ServiceResult<T> r) => r.Error is null
    ? Results.Json(r.Data, statusCode: r.StatusCode)
    : Results.Json(new ApiError(r.Error), statusCode: r.StatusCode);