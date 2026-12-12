using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Todo.Contracts;

namespace Todo.Messaging;

public enum WorkerRole { Orders, Inventory }

public sealed class RabbitMqTopology(IOptions<RabbitMqOptions> options, WorkerRole role)
{
    private readonly RabbitMqOptions settings = options.Value;
    public ActivitySource Activities { get; } = new(role == WorkerRole.Orders ? "Todo.Order.Worker" : "Todo.Inventory.Worker");
    public int RetryCount => settings.RetryCount;
    public string Exchange => role == WorkerRole.Orders ? settings.OrderExchange : settings.InventoryExchange;
    public string Queue => role == WorkerRole.Orders ? settings.OrderResultQueue : settings.InventoryReserveQueue;
    public string OutboxTable => role == WorkerRole.Orders ? "order_outbox_messages" : "inventory_outbox_messages";

    public Task<IConnection> ConnectAsync(CancellationToken ct) => new ConnectionFactory
    {
        HostName = settings.Host,
        Port = settings.Port,
        UserName = settings.Username,
        Password = settings.Password,
        VirtualHost = settings.VirtualHost
    }.CreateConnectionAsync(ct);

    public async Task<IChannel> OpenAsync(IConnection connection, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var channel = await connection.CreateChannelAsync(new CreateChannelOptions(
                publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
            try
            {
                await BindAsync(channel, settings.OrderExchange, settings.InventoryReserveQueue, ct,
                    MessagingEventTypes.OrderCreated, MessagingEventTypes.OrderCancelled);
                await BindAsync(channel, settings.InventoryExchange, settings.OrderResultQueue, ct,
                    MessagingEventTypes.InventoryReserved, MessagingEventTypes.InventoryFailed);
                return channel;
            }
            catch (OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 404 && attempt < RetryCount)
            {
                // Concurrent startup can temporarily report a queue's home node unavailable and close this channel.
                await channel.DisposeAsync();
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    private static async Task BindAsync(IChannel channel, string exchange, string queue, CancellationToken ct,
        params string[] keys)
    {
        await channel.ExchangeDeclareAsync(exchange, ExchangeType.Direct, durable: true, cancellationToken: ct);
        await channel.QueueDeclareAsync(queue, true, false, false, cancellationToken: ct);
        await channel.QueueDeclareAsync(queue + ".dead", true, false, false, cancellationToken: ct);
        foreach (var key in keys)
        {
            await channel.QueueBindAsync(queue, exchange, key, cancellationToken: ct);
        }
    }

    public static async Task PublishAsync(IChannel channel, string exchange, string key, BasicProperties properties,
        ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await channel.BasicPublishAsync(exchange, key, mandatory: true, properties, body, timeout.Token);
    }
}

public static class MessagingRegistration
{
    public static void AddTodoMessaging<THandler>(this IHostApplicationBuilder builder, WorkerRole role)
        where THandler : class, IMessageHandler
    {
        var connection = builder.Configuration.GetConnectionString("postgres")
            ?? throw new InvalidOperationException("ConnectionStrings:postgres is required.");
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connection));
        builder.Services.AddOptions<RabbitMqOptions>()
            .Bind(builder.Configuration.GetSection(RabbitMqOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.Host) && !string.IsNullOrWhiteSpace(o.Username)
                && !string.IsNullOrWhiteSpace(o.Password) && o.RetryCount >= 0,
                "Set RabbitMq host, username, password and a non-negative retry count.")
            .ValidateOnStart();
        builder.Services.AddSingleton(sp => new RabbitMqTopology(sp.GetRequiredService<IOptions<RabbitMqOptions>>(), role));
        builder.Services.AddScoped<IMessageHandler, THandler>();
        builder.Services.AddHostedService<MessageConsumer>();
        builder.Services.AddHostedService<OutboxDispatcher>();
    }
}
