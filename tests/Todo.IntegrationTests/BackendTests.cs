extern alias OrdersApi;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Todo.Contracts;
using Todo.Inventory.Worker.Data;
using Todo.Inventory.Worker.Services;
using Todo.Messaging;
using Todo.Order.Worker.Services;
using Todo.Orders.Data;
using Todo.Orders.Domain;
using Todo.Orders.Messaging;
using Todo.WebApi.Chat;
using Xunit;

namespace Todo.IntegrationTests;

public sealed class BackendTests
{
    public static bool Enabled => Environment.GetEnvironmentVariable("TODO_INTEGRATION") == "1";
    private readonly string pg = $"Host=127.0.0.1;Port=35432;Database=todo_{Guid.NewGuid():N};Username=postgres;Password=todo_test";
    private const string Redis = "127.0.0.1:36379";
    private static readonly string Key = Guid.NewGuid().ToString("N");

    private WebApplicationFactory<T> Api<T>() where T : class =>
        new WebApplicationFactory<T>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Integration");
            builder.UseSetting("Jwt:Key", Key);
            builder.UseSetting("ConnectionStrings:postgres", pg);
            builder.UseSetting("ConnectionStrings:postgresWrite", pg);
            builder.UseSetting("ConnectionStrings:postgresRead", pg);
            builder.UseSetting("Redis:ConnectionString", Redis);
            builder.UseSetting("SignalR:UseRedisBackplane", "true");
        });

    private static async Task<string> Login(HttpClient api, CancellationToken ct)
    {
        var userName = "test" + Guid.NewGuid().ToString("N");
        const string password = "test1234";
        (await api.PostAsJsonAsync("/api/Auth/register", new { userName, password, email = userName + "@example.org" }, ct))
            .EnsureSuccessStatusCode();
        var login = await api.PostAsJsonAsync("/api/Auth/login", new { userName, password }, ct);
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("token").GetString()!;
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return token;
    }

    private IHost Worker(WorkerRole role, string prefix)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Configuration["ConnectionStrings:postgres"] = pg;
        builder.Configuration["RabbitMq:Host"] = "127.0.0.1";
        builder.Configuration["RabbitMq:Port"] = "25673";
        builder.Configuration["RabbitMq:Username"] = "todo_test";
        builder.Configuration["RabbitMq:Password"] = "todo_test";
        builder.Configuration["RabbitMq:RetryCount"] = "1";
        builder.Configuration["RabbitMq:OrderExchange"] = prefix + ".orders";
        builder.Configuration["RabbitMq:InventoryExchange"] = prefix + ".inventory";
        builder.Configuration["RabbitMq:InventoryReserveQueue"] = prefix + ".reserve";
        builder.Configuration["RabbitMq:OrderResultQueue"] = prefix + ".result";
        if (role == WorkerRole.Inventory)
        {
            InventoryWorker.Configure(builder);
        }
        else
        {
            OrderWorker.Configure(builder);
        }
        return builder.Build();
    }

    private static async Task Eventually(Func<Task<bool>> check, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (!await check())
        {
            await Task.Delay(100, timeout.Token);
        }
    }

    [Fact(SkipUnless = nameof(Enabled), Skip = "Start tests/compose.yaml and set TODO_INTEGRATION=1")]
    public async Task TwoHostsShareChatAndAtomicEngagement()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var one = Api<ChatHub>();
        await using var two = Api<ChatHub>();
        using var client = one.CreateClient();
        var token = await Login(client, ct);
        var item = await client.PostAsJsonAsync("/api/TodoItems", new { name = "test" }, ct);
        var id = (await item.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetInt64();
        const string path = "/api/todo-engagement";
        var claims = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            var response = await client.PostAsync(path + "/checkin/claim", null, ct);
            return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        }));
        Assert.Single(claims, r => r.GetProperty("claimed").GetBoolean());
        Assert.All(claims, r => Assert.Equal(5, r.GetProperty("totalPoints").GetInt64()));
        var now = DateTime.UtcNow;
        var summary = await client.GetFromJsonAsync<JsonElement>(
            $"{path}/checkin/summary?year={now.Year}&month={now.Month}", ct);
        Assert.Equal(now.Day, summary.GetProperty("checkedDays")[0].GetInt32());
        var view = await client.PostAsync($"{path}/hot/{id}/view", null, ct);
        Assert.Equal(1, (await view.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("score").GetDouble());
        var slots = $"{path}/apply/{id}";
        (await client.PostAsJsonAsync(slots + "/stock", new { stock = 1 }, ct)).EnsureSuccessStatusCode();
        using var other = two.CreateClient();
        await Login(other, ct);
        Assert.Empty((await other.GetFromJsonAsync<JsonElement>(path + "/hot/top", ct))
            .GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"{path}/hot/{id}/view", null, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(slots + "/stock", new { stock = 5 }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await other.PostAsync(slots + "/claim", null, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await other.PostAsync(slots + "/claim", null, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(slots + "/claim", null, ct)).StatusCode);

        HubConnection Connect(WebApplicationFactory<ChatHub> factory) => new HubConnectionBuilder()
            .WithUrl(new Uri(factory.Server.BaseAddress, "/hubs/chat"), options =>
            {
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
            }).Build();

        var room = Guid.NewGuid().ToString("N");
        await using var first = Connect(one);
        await using var second = Connect(two);
        var received = new TaskCompletionSource<ChatMessageDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        second.On<ChatMessageDto>("RoomMessageReceived", message => received.TrySetResult(message));
        await Task.WhenAll(first.StartAsync(ct), second.StartAsync(ct));
        await Task.WhenAll(first.InvokeAsync("JoinRoomAsync", room, ct), second.InvokeAsync("JoinRoomAsync", room, ct));
        await first.InvokeAsync("SendRoomMessageAsync", room, "across hosts", ct);
        var message = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("across hosts", message.Content);
        await first.InvokeAsync("LeaveRoomAsync", room, ct);
        using var scope = two.Services.CreateScope();
        var rooms = scope.ServiceProvider.GetRequiredService<IChatRoomRedisService>();
        Assert.Equal(message.UserId, Assert.Single((await rooms.GetRoomSnapshotAsync(room, cancellationToken: ct)).Members));
        await second.InvokeAsync("LeaveRoomAsync", room, ct);
        Assert.Empty((await rooms.GetRoomSnapshotAsync(room, cancellationToken: ct)).Members);
    }

    [Fact(SkipUnless = nameof(Enabled), Skip = "Start tests/compose.yaml and set TODO_INTEGRATION=1")]
    public async Task OrdersAreIdempotentAndBoundedByStock()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var api = Api<ChatHub>();
        await using var ordersApi = Api<OrdersApi::Program>();
        using var auth = api.CreateClient();
        using var client = ordersApi.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await Login(auth, ct));
        var prefix = Guid.NewGuid().ToString("N");
        using var orders = Worker(WorkerRole.Orders, prefix);
        using var inventory = Worker(WorkerRole.Inventory, prefix);
        await using var scope = orders.Services.CreateAsyncScope();
        await using var inventoryScope = inventory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
        var stock = inventoryScope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        await stock.Database.MigrateAsync(ct);
        stock.InventoryStocks.Add(new InventoryStock { Sku = prefix, AvailableQuantity = 5, UpdatedAtUtc = DateTimeOffset.UtcNow });
        await stock.SaveChangesAsync(ct);
        await orders.StartAsync(ct);
        await inventory.StartAsync(ct);
        try
        {
            var request = new { clientRequestId = Guid.NewGuid(), sku = prefix, quantity = 3 };
            const string url = "/api/orders";
            var replies = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.PostAsJsonAsync(url, request, ct)));
            Assert.All(replies, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
            var receipts = await Task.WhenAll(replies.Select(r => r.Content.ReadAsStringAsync(ct)));
            Assert.Single(receipts.Distinct());
            var location = Assert.Single(replies.Select(r => r.Headers.Location).Distinct())!;
            var id = Guid.Parse(location.ToString().Split('/').Last());
            Assert.Equal(1, await db.OrderOutboxMessages.CountAsync(m => m.CorrelationId == id, ct));
            var conflict = await client.PostAsJsonAsync(url, request with { quantity = 4 }, ct);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            await Eventually(() => db.Orders.AnyAsync(x => x.Id == id && x.Status == OrderStatus.Reserved, ct), ct);
            Assert.Equal(2, await stock.InventoryStocks.Where(x => x.Sku == prefix).Select(x => x.AvailableQuantity).SingleAsync(ct));
            var created = await db.OrderOutboxMessages.AsNoTracking().SingleAsync(x => x.CorrelationId == id, ct);
            Assert.NotNull(created.PublishedOnUtc);
            var broker = orders.Services.GetRequiredService<RabbitMqTopology>();
            await using var connection = await broker.ConnectAsync(ct);
            await using var channel = await broker.OpenAsync(connection, ct);
            await RabbitMqTopology.PublishAsync(channel, broker.Exchange, created.EventType, new BasicProperties(),
                System.Text.Encoding.UTF8.GetBytes(created.Payload), ct);
            var next = await client.PostAsJsonAsync(url, request with { clientRequestId = Guid.NewGuid() }, ct);
            var secondId = Guid.Parse(next.Headers.Location!.ToString().Split('/').Last());
            await Eventually(() => db.Orders.AnyAsync(x => x.Id == secondId && x.Status == OrderStatus.Cancelled, ct), ct);
            Assert.Equal(2, await stock.InventoryStocks.Where(x => x.Sku == prefix).Select(x => x.AvailableQuantity).SingleAsync(ct));
            Assert.Equal(1, await stock.InventoryOutboxMessages.CountAsync(x => x.CorrelationId == id, ct));

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await Login(auth, ct));
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(location, ct)).StatusCode);
            var other = await client.PostAsJsonAsync(url, request, ct);
            Assert.Equal(HttpStatusCode.Created, other.StatusCode);
            Assert.NotEqual(location, other.Headers.Location);

            // Malformed input goes to the dead-letter queue, not a hot requeue loop.
            await RabbitMqTopology.PublishAsync(channel, broker.Exchange, created.EventType, new BasicProperties(),
                "{"u8.ToArray(), ct);
            await Eventually(async () => await channel.MessageCountAsync(prefix + ".reserve.dead", ct) == 1, ct);

            // Mandatory publishing must surface a missing binding; the row remains unpublished.
            var bad = new OrderOutboxMessage
            {
                MessageId = Guid.NewGuid(), CorrelationId = id, Payload = "{}", EventType = "unbound",
                OccurredOnUtc = DateTimeOffset.UtcNow
            };
            db.OrderOutboxMessages.Add(bad);
            await db.SaveChangesAsync(ct);
            await Eventually(() => db.OrderOutboxMessages.AnyAsync(x => x.Id == bad.Id &&
                x.PublishedOnUtc == null && x.LastError != null && x.RetryCount == 2, ct), ct);
        }
        finally
        {
            await orders.StopAsync(CancellationToken.None);
            await inventory.StopAsync(CancellationToken.None);
        }
    }

    [Theory(SkipUnless = nameof(Enabled), Skip = "Start tests/compose.yaml and set TODO_INTEGRATION=1")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutReleasesStockExactlyOnce(bool reserveFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        var prefix = Guid.NewGuid().ToString("N");
        using var orders = Worker(WorkerRole.Orders, prefix);
        using var inventory = Worker(WorkerRole.Inventory, prefix);
        await using var scope = orders.Services.CreateAsyncScope();
        await using var inventoryScope = inventory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
        var stock = inventoryScope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        await db.Database.MigrateAsync(ct);
        await stock.Database.MigrateAsync(ct);
        var order = new Orders.Domain.Order
        {
            Id = Guid.NewGuid(), Sku = prefix, Quantity = 2, OwnerId = prefix, ClientRequestId = Guid.NewGuid(),
            CreatedAtUtc = DateTimeOffset.UtcNow.AddHours(-1), ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync(ct);
        stock.InventoryStocks.Add(new InventoryStock { Sku = prefix, AvailableQuantity = 5, UpdatedAtUtc = DateTimeOffset.UtcNow });
        await stock.SaveChangesAsync(ct);
        var handler = new InventoryHandler(stock);
        var created = JsonSerializer.SerializeToUtf8Bytes(new OrderCreatedEvent
        {
            MessageId = Guid.NewGuid(), OrderId = order.Id, Sku = prefix, Quantity = order.Quantity
        });
        Task<int> Available() => stock.InventoryStocks.Where(x => x.Sku == prefix).Select(x => x.AvailableQuantity).SingleAsync(ct);
        if (reserveFirst)
        {
            await handler.HandleAsync(MessagingEventTypes.OrderCreated, created, ct);
            Assert.Equal(3, await Available());
        }
        await OrderTimeoutWorker.ExpireAsync(db, ct);
        var cancel = await db.OrderOutboxMessages.SingleAsync(m => m.CorrelationId == order.Id, ct);
        Assert.Equal(MessagingEventTypes.OrderCancelled, cancel.EventType);
        var body = System.Text.Encoding.UTF8.GetBytes(cancel.Payload);
        await handler.HandleAsync(cancel.EventType, body, ct);
        await handler.HandleAsync(cancel.EventType, body, ct);
        await handler.HandleAsync(MessagingEventTypes.OrderCreated, created, ct);
        Assert.Equal(5, await Available());
        var result = new InventoryResultHandler(db);
        await result.HandleAsync(MessagingEventTypes.InventoryReserved, JsonSerializer.SerializeToUtf8Bytes(
            new InventoryResultEvent { MessageId = Guid.NewGuid(), OrderId = order.Id, EventType = MessagingEventTypes.InventoryReserved }), ct);
        Assert.Equal(OrderStatus.Cancelled, await db.Orders.Where(x => x.Id == order.Id).Select(x => x.Status).SingleAsync(ct));
    }

    [Fact(SkipUnless = nameof(Enabled), Skip = "Start tests/compose.yaml and set TODO_INTEGRATION=1")]
    public async Task ConcurrentReservationsCannotOversell()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = Worker(WorkerRole.Inventory, Guid.NewGuid().ToString("N"));
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        await db.Database.MigrateAsync(ct);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var attempt = host.Services.CreateAsyncScope();
            var message = new OrderCreatedEvent
            {
                MessageId = Guid.NewGuid(), OrderId = Guid.NewGuid(), Sku = "DEMO", Quantity = 30
            };
            await attempt.ServiceProvider.GetRequiredService<IMessageHandler>().HandleAsync(
                MessagingEventTypes.OrderCreated, JsonSerializer.SerializeToUtf8Bytes(message), ct);
        }));
        Assert.Equal(10, await db.InventoryStocks.Select(x => x.AvailableQuantity).SingleAsync(ct));
        Assert.Equal(3, await db.InventoryOutboxMessages.CountAsync(x => x.EventType == MessagingEventTypes.InventoryReserved, ct));
        Assert.Equal(5, await db.InventoryOutboxMessages.CountAsync(x => x.EventType == MessagingEventTypes.InventoryFailed, ct));
    }

    private sealed class FailingHandler : IMessageHandler
    {
        public int Attempts { get; private set; }

        public Task HandleAsync(string routingKey, ReadOnlyMemory<byte> body, CancellationToken ct)
        {
            Attempts++;
            throw new TimeoutException("Simulated database timeout");
        }
    }

    [Fact(SkipUnless = nameof(Enabled), Skip = "Start tests/compose.yaml and set TODO_INTEGRATION=1")]
    public async Task ConsumerRetriesTransientFailuresThenParksTheMessage()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = Worker(WorkerRole.Inventory, Guid.NewGuid().ToString("N"));
        var broker = host.Services.GetRequiredService<RabbitMqTopology>();
        var handler = new FailingHandler();
        await using var services = new ServiceCollection().AddSingleton<IMessageHandler>(handler).BuildServiceProvider();
        using var consumer = new MessageConsumer(broker, services.GetRequiredService<IServiceScopeFactory>(),
            host.Services.GetRequiredService<ILogger<MessageConsumer>>());
        await using var connection = await broker.ConnectAsync(ct);
        await using var channel = await broker.OpenAsync(connection, ct);
        await consumer.StartAsync(ct);
        try
        {
            await RabbitMqTopology.PublishAsync(channel, "", broker.Queue, new BasicProperties(), "{}"u8.ToArray(), ct);
            await Eventually(async () => await channel.MessageCountAsync(broker.Queue + ".dead", ct) == 1, ct);
            Assert.Equal(2, handler.Attempts);
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
        }
    }
}
