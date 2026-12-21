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
// ilija
builder.Services.AddSingleton<RedisSaleService>();
// stefan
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

// ilija
app.MapPost("/api/sales", async (CreateSaleRequest req, RedisSaleService sales) =>
    ToHttp(await sales.CreateAsync(req)));
    
app.MapGet("/api/sales", async (RedisSaleService sales) =>
    ToHttp(await sales.GetAllAsync()));

app.MapGet("/api/sales/{id}", async (string id, RedisSaleService sales) =>
    ToHttp(await sales.GetByIdAsync(id)));

// stefan

app.Run();


static IResult ToHttp<T>(ServiceResult<T> r) => r.Error is null
    ? Results.Json(r.Data, statusCode: r.StatusCode)
    : Results.Json(new ApiError(r.Error), statusCode: r.StatusCode);