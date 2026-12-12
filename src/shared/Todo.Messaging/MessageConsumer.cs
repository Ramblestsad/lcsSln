using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Todo.Messaging;

public interface IMessageHandler
{
    Task HandleAsync(string routingKey, ReadOnlyMemory<byte> body, CancellationToken ct);
}

public sealed class MessageConsumer(RabbitMqTopology broker, IServiceScopeFactory scopes,
    ILogger<MessageConsumer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var connection = await broker.ConnectAsync(stoppingToken);
        await using var channel = await broker.OpenAsync(connection, stoppingToken);
        await channel.BasicQosAsync(0, 1, false, stoppingToken);
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, message) =>
        {
            try
            {
                await ProcessAsync(channel, message, stoppingToken);
                await channel.BasicAckAsync(message.DeliveryTag, false, stoppingToken);
            }
            catch (Exception ex)
            {
                // Closing the channel returns an unacknowledged delivery to the broker.
                failure.TrySetException(ex);
            }
        };
        await channel.BasicConsumeAsync(broker.Queue, false, consumer, stoppingToken);
        await failure.Task.WaitAsync(stoppingToken);
    }

    private async Task ProcessAsync(IChannel channel, BasicDeliverEventArgs message, CancellationToken ct)
    {
        using var activity = broker.Activities.StartActivity("rabbitmq.consume", System.Diagnostics.ActivityKind.Consumer);
        activity?.SetTag("messaging.system", "rabbitmq");
        activity?.SetTag("messaging.destination.name", broker.Queue);
        activity?.SetTag("messaging.rabbitmq.routing_key", message.RoutingKey);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IMessageHandler>()
                    .HandleAsync(message.RoutingKey, message.Body, ct);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (ex is JsonException or InvalidDataException || attempt >= broker.RetryCount)
                {
                    activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.Message);
                    logger.LogError(ex, "Moving {Type} {MessageId} to {Queue}.dead",
                        message.RoutingKey, message.BasicProperties.MessageId, broker.Queue);
                    var properties = new BasicProperties(message.BasicProperties)
                    {
                        Persistent = true,
                        Type = message.RoutingKey,
                        Expiration = null
                    };
                    await RabbitMqTopology.PublishAsync(channel, "", broker.Queue + ".dead", properties, message.Body, ct);
                    return;
                }

                logger.LogWarning(ex, "Retrying {Type} attempt {Attempt}", message.RoutingKey, attempt + 1);
                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), ct);
            }
        }
    }
}
